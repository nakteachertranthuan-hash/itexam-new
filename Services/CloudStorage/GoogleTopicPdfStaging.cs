using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Upload;
using itexam_v2.Services.Practices;
using DriveFile=Google.Apis.Drive.v3.Data.File;

namespace itexam_v2.Services.CloudStorage
{
    internal sealed class TopicPdfFolderMapping
    {
        internal int SchoolId;
        internal string SchoolFolder,TemplateFolder;
        internal bool Same(TopicPdfFolderMapping other)=>other!=null&&SchoolId==other.SchoolId&&
            SchoolFolder==other.SchoolFolder&&TemplateFolder==other.TemplateFolder;
    }

    // Read-only lookup. Never invokes PracticeFolderResolver (which provisions and deletes).
    internal interface ITopicPdfFolderLookup
    {
        Task<TopicPdfFolderMapping> FindExactAsync(int schoolId);
    }

    internal sealed class SqlTopicPdfFolderLookup : ITopicPdfFolderLookup
    {
        private readonly string _cs;
        internal SqlTopicPdfFolderLookup(string cs){_cs=cs??throw new ArgumentNullException(nameof(cs));}

        public async Task<TopicPdfFolderMapping> FindExactAsync(int schoolId)
        {
            if(schoolId<=0)return null;
            string school="s"+schoolId.ToString(CultureInfo.InvariantCulture),template=school+"/template";
            using(var c=new SqlConnection(_cs))
            {
                await c.OpenAsync().ConfigureAwait(false);
                using(var tx=c.BeginTransaction(IsolationLevel.Serializable))
                {
                    string schoolFolder=null,templateFolder=null;int count=0;
                    using(var cmd=new SqlCommand(@"SELECT FolderKey,FolderId FROM dbo.PracticeDriveFolders
 WHERE FolderKey IN(@school,@template)",c,tx){CommandTimeout=10})
                    {
                        cmd.Parameters.Add("@school",SqlDbType.VarChar,200).Value=school;
                        cmd.Parameters.Add("@template",SqlDbType.VarChar,200).Value=template;
                        using(var reader=await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                        {
                            while(await reader.ReadAsync().ConfigureAwait(false))
                            {
                                count++;
                                string key=reader.GetString(0),id=reader.GetString(1);
                                if(key==school&&schoolFolder==null)schoolFolder=id;
                                else if(key==template&&templateFolder==null)templateFolder=id;
                                else return null; // SQL may match case/trailing aliases; don't accept them.
                            }
                        }
                    }
                    if(count!=2||!GoogleTopicPdfStaging.NonRootId(schoolFolder)||!GoogleTopicPdfStaging.NonRootId(templateFolder)||
                        string.Equals(schoolFolder,templateFolder,StringComparison.OrdinalIgnoreCase))return null;
                    // Reverse alias detection is intentionally conservative: SQL
                    // CI comparison catches a differently cased/trailing alias,
                    // even though Drive itself treats opaque IDs as case sensitive.
                    using(var cmd=new SqlCommand(@"SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders
 WHERE FolderId COLLATE Latin1_General_100_CI_AS IN(@schoolId,@templateId)",c,tx){CommandTimeout=10})
                    {
                        cmd.Parameters.Add("@schoolId",SqlDbType.VarChar,128).Value=schoolFolder;
                        cmd.Parameters.Add("@templateId",SqlDbType.VarChar,128).Value=templateFolder;
                        if((long)await cmd.ExecuteScalarAsync().ConfigureAwait(false)!=2L)return null;
                    }
                    tx.Commit();
                    return new TopicPdfFolderMapping{SchoolId=schoolId,SchoolFolder=schoolFolder,TemplateFolder=templateFolder};
                }
            }
        }
    }

    // Source-only adapter; no live/default constructor or credential. Tests explicitly
    // inject a no-network HTTP factory. Future authenticated composition is a separate gate.
    internal sealed class GoogleTopicPdfStaging : ITopicPdfStaging,IDisposable
    {
        internal const string RequestMarker="itexamTopicPdfRequest",RoleMarker="itexamTopicPdfRole",
            TopicMarker="itexamTopicPdfTopic",SchoolMarker="itexamTopicPdfSchool",HashMarker="itexamTopicPdfSha256";
        internal const string FolderMime="application/vnd.google-apps.folder";
        private const string FileFields="id,mimeType,parents,ownedByMe,owners(permissionId,me,emailAddress),writersCanShare,driveId,trashed,shared,version,headRevisionId,size,sha256Checksum,appProperties,isAppAuthorized,permissionIds";
        private const string PermissionFields="nextPageToken,permissions(id,type,role,emailAddress,deleted,pendingOwner,view,expirationTime,allowFileDiscovery,permissionDetails(permissionType,role,inherited,inheritedFrom))";
        private readonly DriveService _drive;
        private readonly ITopicPdfFolderLookup _lookup;
        private readonly string _ownerEmail;

        internal GoogleTopicPdfStaging(ITopicPdfFolderLookup lookup,IHttpClientFactory transport,string expectedOwnerEmail)
        {
            _lookup=lookup??throw new ArgumentNullException(nameof(lookup));
            if(transport==null)throw new ArgumentNullException(nameof(transport));
            if(string.IsNullOrWhiteSpace(expectedOwnerEmail))throw new ArgumentException("Missing exact private owner.");
            _ownerEmail=expectedOwnerEmail.Trim();
            _drive=new DriveService(new BaseClientService.Initializer{
                HttpClientFactory=transport,ApplicationName="ITExam.TopicPdfStaging",
                DefaultExponentialBackOffPolicy=ExponentialBackOffPolicy.None
            });
            // Own a dedicated SDK service; never modify the shared legacy client.
            _drive.HttpClient.MessageHandler.NumTries=1;
            _drive.HttpClient.MessageHandler.FollowRedirect=false;
        }
        public void Dispose()=>_drive.Dispose();
        internal static bool NonRootId(string id)=>TopicPdfPolicy.DriveId(id)&&!string.Equals(id,"root",StringComparison.OrdinalIgnoreCase);
        private static string Hex(byte[] sha)=>BitConverter.ToString(sha).Replace("-","").ToLowerInvariant();
        private static bool Exact(string a,string b)=>string.Equals(a,b,StringComparison.Ordinal);
        private bool SameEmail(string email)=>!string.IsNullOrWhiteSpace(email)&&string.Equals(email,_ownerEmail,StringComparison.OrdinalIgnoreCase);
        private static bool SafeExpected(TopicPdfRead e)=>e!=null&&e.RequestId!=Guid.Empty&&e.TopicId>0&&e.SchoolId>0&&
            !string.IsNullOrWhiteSpace(e.SchoolCode)&&NonRootId(e.Id)&&NonRootId(e.FolderId)&&e.Id!=e.FolderId&&
            e.Length>=8&&e.Length<=PracticeInstructionUpload.MaxBytes&&e.Sha256?.Length==32;

        private sealed class PathProof
        {
            internal TopicPdfFolderMapping Mapping;
            internal string OwnerId;
            internal DriveFile Root,School,Template;
            internal bool Same(PathProof p)=>p!=null&&Mapping.Same(p.Mapping)&&OwnerId==p.OwnerId&&
                Stable(Root,p.Root)&&Stable(School,p.School)&&Stable(Template,p.Template);
        }

        private async Task<string> OwnerAsync(CancellationToken token)
        {
            var q=_drive.About.Get();q.Fields="user(permissionId,me,emailAddress)";
            var response=await q.ExecuteAsync(token).ConfigureAwait(false);
            var u=response?.User;
            return u!=null&&u.Me==true&&!string.IsNullOrWhiteSpace(u.PermissionId)&&SameEmail(u.EmailAddress)?u.PermissionId:null;
        }

        private async Task<DriveFile> GetAsync(string id,CancellationToken token)
        {
            var q=_drive.Files.Get(id);q.Fields=FileFields;q.SupportsAllDrives=false;
            return await q.ExecuteAsync(token).ConfigureAwait(false);
        }

        private bool Private(DriveFile f,string owner,bool root=false)
        {
            if(f==null||!NonRootId(f.Id)||f.Version.GetValueOrDefault()<=0||f.OwnedByMe!=true||
                !string.IsNullOrEmpty(f.DriveId)||f.Trashed!=false||f.Shared!=false||
                (!root&&f.WritersCanShare!=false)||f.Owners?.Count!=1)return false;
            var u=f.Owners[0];
            if(u==null||u.Me!=true||!Exact(u.PermissionId,owner)||(!string.IsNullOrEmpty(u.EmailAddress)&&!SameEmail(u.EmailAddress)))return false;
            // If returned, permissionIds must agree with the complete list below.
            return f.PermissionIds==null||(f.PermissionIds.Count==1&&Exact(f.PermissionIds[0],owner));
        }

        private bool OwnerPermission(Permission p,string owner)
        {
            if(p==null||p.Type!="user"||p.Role!="owner"||!Exact(p.Id,owner)||p.Deleted==true||
                p.PendingOwner==true||!string.IsNullOrEmpty(p.View)||p.ExpirationTimeDateTimeOffset.HasValue||
                p.AllowFileDiscovery==true||(!string.IsNullOrEmpty(p.EmailAddress)&&!SameEmail(p.EmailAddress)))return false;
            // My Drive may omit details; accept only together with the full effective
            // owner list and exact independently verified owner-only ancestor chain.
            return p.PermissionDetails==null||p.PermissionDetails.All(d=>d!=null&&d.Role=="owner"&&
                d.PermissionType=="file"&&d.Inherited==false&&string.IsNullOrEmpty(d.InheritedFrom));
        }

        private async Task<bool> OwnerOnlyAsync(string id,string owner,CancellationToken token)
        {
            var q=_drive.Permissions.List(id);
            q.Fields=PermissionFields;q.SupportsAllDrives=false;q.PageSize=100;q.IncludePermissionsForView="published";
            var tokens=new HashSet<string>(StringComparer.Ordinal);int total=0;
            for(int pageNo=0;pageNo<10;pageNo++)
            {
                var page=await q.ExecuteAsync(token).ConfigureAwait(false);
                if(page?.Permissions==null)return false;
                foreach(var p in page.Permissions)
                {
                    if(++total!=1||!OwnerPermission(p,owner))return false;
                }
                if(string.IsNullOrEmpty(page.NextPageToken))return total==1;
                if(!tokens.Add(page.NextPageToken))return false;
                q.PageToken=page.NextPageToken;
            }
            return false;
        }

        private static bool Parent(DriveFile f,string parent)=>parent==null?
            f.Parents==null||f.Parents.Count==0:f.Parents?.Count==1&&Exact(f.Parents[0],parent);
        private static bool Stable(DriveFile a,DriveFile b)=>a!=null&&b!=null&&Exact(a.Id,b.Id)&&a.Version==b.Version&&
            Exact(a.HeadRevisionId,b.HeadRevisionId)&&Exact(a.MimeType,b.MimeType)&&a.OwnedByMe==b.OwnedByMe&&
            a.Shared==b.Shared&&a.Trashed==b.Trashed&&a.WritersCanShare==b.WritersCanShare&&Exact(a.DriveId,b.DriveId)&&
            (a.Parents??new List<string>()).SequenceEqual(b.Parents??new List<string>(),StringComparer.Ordinal);
        private bool Folder(DriveFile f,string id,string parent,string owner,bool root=false)=>
            Private(f,owner,root)&&f.MimeType==FolderMime&&(root||Exact(f.Id,id))&&Parent(f,parent);

        private async Task<DriveFile> VerifyFolderAsync(string id,string parent,string owner,CancellationToken token,bool root=false)
        {
            var first=await GetAsync(id,token).ConfigureAwait(false);
            if(!Folder(first,id,parent,owner,root)||!await OwnerOnlyAsync(first.Id,owner,token).ConfigureAwait(false))return null;
            var last=await GetAsync(id,token).ConfigureAwait(false);
            return Folder(last,id,parent,owner,root)&&Stable(first,last)?last:null;
        }

        private async Task<PathProof> VerifyPathAsync(int schoolId,CancellationToken token)
        {
            var m=await _lookup.FindExactAsync(schoolId).ConfigureAwait(false);
            if(m==null||m.SchoolId!=schoolId||!NonRootId(m.SchoolFolder)||!NonRootId(m.TemplateFolder)||
                string.Equals(m.SchoolFolder,m.TemplateFolder,StringComparison.OrdinalIgnoreCase))return null;
            var owner=await OwnerAsync(token).ConfigureAwait(false);
            if(owner==null)return null;
            var root=await VerifyFolderAsync("root",null,owner,token,true).ConfigureAwait(false);
            if(root==null||root.Id==m.SchoolFolder||root.Id==m.TemplateFolder)return null;
            var school=await VerifyFolderAsync(m.SchoolFolder,root.Id,owner,token).ConfigureAwait(false);
            if(school==null)return null;
            var template=await VerifyFolderAsync(m.TemplateFolder,school.Id,owner,token).ConfigureAwait(false);
            if(template==null)return null;
            // Detect mapping or ancestor version/identity drift during descendant proof.
            if(!m.Same(await _lookup.FindExactAsync(schoolId).ConfigureAwait(false)))return null;
            var rootAfter=await GetAsync("root",token).ConfigureAwait(false);
            var schoolAfter=await GetAsync(m.SchoolFolder,token).ConfigureAwait(false);
            var templateAfter=await GetAsync(m.TemplateFolder,token).ConfigureAwait(false);
            if(!Folder(rootAfter,"root",null,owner,true)||!Folder(schoolAfter,m.SchoolFolder,root.Id,owner)||
                !Folder(templateAfter,m.TemplateFolder,school.Id,owner)||!Stable(root,rootAfter)||!Stable(school,schoolAfter)||!Stable(template,templateAfter))return null;
            if(!Exact(await OwnerAsync(token).ConfigureAwait(false),owner))return null;
            return new PathProof{Mapping=m,OwnerId=owner,Root=rootAfter,School=schoolAfter,Template=templateAfter};
        }

        public async Task<TopicPdfFolderProof> FindExistingFolderAsync(int schoolId,string schoolCode)
        {
            if(schoolId<=0||string.IsNullOrWhiteSpace(schoolCode))return null;
            try
            {
                using(var ttl=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                {
                    var p=await VerifyPathAsync(schoolId,ttl.Token).ConfigureAwait(false);
                    return p==null?null:new TopicPdfFolderProof{SchoolId=schoolId,SchoolCode=schoolCode,Id=p.Template.Id,
                        ExactSchoolPath=true,NativeFolder=true,OwnedByMe=true,OwnerOnly=true,NonShared=true,NotTrashed=true,WritersCannotShare=true};
                }
            }
            catch(Exception){return null;}
        }

        public async Task<string> AllocateIdAsync()
        {
            try
            {
                using(var ttl=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                {
                    var request=_drive.Files.GenerateIds();request.Count=1;request.Space="drive";request.Fields="ids,space,kind";
                    var r=await request.ExecuteAsync(ttl.Token).ConfigureAwait(false);
                    if(r?.Ids?.Count==1&&r.Space=="drive"&&r.Kind=="drive#generatedIds"&&NonRootId(r.Ids[0]))return r.Ids[0];
                }
            }
            catch(Exception){/* no file created; generic failure below */}
            throw new IOException("Không thể cấp mã PDF riêng tư.");
        }

        private static Dictionary<string,string> Markers(TopicPdfRead e)=>new Dictionary<string,string>(StringComparer.Ordinal){
            [RequestMarker]=e.RequestId.ToString("N"),[RoleMarker]=TopicPdfPolicy.MarkerRole,
            [TopicMarker]=e.TopicId.ToString(CultureInfo.InvariantCulture),[SchoolMarker]=e.SchoolId.ToString(CultureInfo.InvariantCulture),[HashMarker]=Hex(e.Sha256)};
        private static bool ExactMarkers(DriveFile f,TopicPdfRead e)
        {
            var expected=Markers(e);
            return f.AppProperties!=null&&f.AppProperties.Count==expected.Count&&expected.All(kv=>f.AppProperties.TryGetValue(kv.Key,out string value)&&Exact(value,kv.Value));
        }

        public async Task CreateIfAbsentAsync(TopicPdfCreate r)
        {
            try
            {
                if(r==null||r.Bytes==null||r.Sha256==null)throw new InvalidOperationException();
                byte[] bytes=(byte[])r.Bytes.Clone();string name=r.Name;
                var e=new TopicPdfRead{RequestId=r.RequestId,TopicId=r.TopicId,SchoolId=r.SchoolId,SchoolCode=r.SchoolCode,
                    Id=r.Id,FolderId=r.FolderId,Length=bytes.Length,Sha256=(byte[])r.Sha256.Clone()};
                if(!SafeExpected(e)||!TopicPdfPolicy.BytesEqual(TopicPdfPolicy.Digest(bytes),e.Sha256)||
                   string.IsNullOrWhiteSpace(name)||!name.StartsWith("[p"+r.TopicId.ToString(CultureInfo.InvariantCulture)+"] ",StringComparison.Ordinal)||
                   !name.EndsWith(".pdf",StringComparison.Ordinal)||name.Any(char.IsControl)||name.Contains("/")||name.Contains("\\"))
                    throw new InvalidOperationException();
                int tail=Math.Min(bytes.Length,2048);
                if(Encoding.ASCII.GetString(bytes,0,5)!="%PDF-"||Encoding.ASCII.GetString(bytes,bytes.Length-tail,tail).IndexOf("%%EOF",StringComparison.Ordinal)<0)
                    throw new InvalidOperationException();
                using(var ttl=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                {
                    var path=await VerifyPathAsync(e.SchoolId,ttl.Token).ConfigureAwait(false);
                    if(path==null||path.Template.Id!=e.FolderId||e.Id==path.Root.Id||e.Id==path.School.Id||e.Id==path.Template.Id)
                        throw new InvalidOperationException();
                    using(var stream=new MemoryStream(bytes,false))
                    {
                        // Single SDK initiation, one allocated binary identity. No
                        // DriveRetry/upload re-submission, no update/copy/delete/permissions writes.
                        var create=_drive.Files.Create(new DriveFile{Id=e.Id,Name=name,MimeType=PracticeInstructionUpload.PdfMimeType,
                            Parents=new[]{e.FolderId},WritersCanShare=false,AppProperties=Markers(e)},stream,PracticeInstructionUpload.PdfMimeType);
                        create.SupportsAllDrives=false;create.IgnoreDefaultVisibility=true;create.Fields="id";create.ChunkSize=5*1024*1024;
                        var progress=await create.UploadAsync(ttl.Token).ConfigureAwait(false);
                        if(progress.Status!=UploadStatus.Completed||create.ResponseBody?.Id!=e.Id)throw new IOException();
                    }
                }
                // Response above is NOT readback or publication authorization.
            }
            catch(Exception){throw new IOException("Chưa xác nhận được bản PDF riêng tư.");}
        }

        private bool File(DriveFile f,TopicPdfRead e,string owner)=>
            Private(f,owner)&&Exact(f.Id,e.Id)&&f.MimeType==PracticeInstructionUpload.PdfMimeType&&Parent(f,e.FolderId)&&
            f.IsAppAuthorized==true&&!string.IsNullOrWhiteSpace(f.HeadRevisionId)&&f.Size==e.Length&&
            !string.IsNullOrEmpty(f.Sha256Checksum)&&f.Sha256Checksum.Length==64&&
            string.Equals(f.Sha256Checksum,Hex(e.Sha256),StringComparison.OrdinalIgnoreCase)&&ExactMarkers(f,e);

        public async Task<TopicPdfFileProof> ReadExactAsync(TopicPdfRead expected)
        {
            if(expected==null||expected.Sha256==null)return null;
            var e=new TopicPdfRead{RequestId=expected.RequestId,TopicId=expected.TopicId,SchoolId=expected.SchoolId,SchoolCode=expected.SchoolCode,
                Id=expected.Id,FolderId=expected.FolderId,Length=expected.Length,Sha256=(byte[])expected.Sha256.Clone()};
            if(!SafeExpected(e))return null;
            try
            {
                using(var ttl=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                {
                    var p=await VerifyPathAsync(e.SchoolId,ttl.Token).ConfigureAwait(false);
                    if(p==null||p.Template.Id!=e.FolderId||e.Id==p.Root.Id||e.Id==p.School.Id)return null;
                    var first=await GetAsync(e.Id,ttl.Token).ConfigureAwait(false);
                    if(!File(first,e,p.OwnerId)||!await OwnerOnlyAsync(e.Id,p.OwnerId,ttl.Token).ConfigureAwait(false))return null;
                    var last=await GetAsync(e.Id,ttl.Token).ConfigureAwait(false);
                    if(!File(last,e,p.OwnerId)||!Stable(first,last))return null;
                    var pathAfter=await VerifyPathAsync(e.SchoolId,ttl.Token).ConfigureAwait(false);
                    if(!p.Same(pathAfter))return null;
                    // Final fresh metadata ties proof to the same binary revision and
                    // effective-permission version after ancestor reads. Missing SHA is HOLD.
                    var final=await GetAsync(e.Id,ttl.Token).ConfigureAwait(false);
                    if(!File(final,e,p.OwnerId)||!Stable(last,final))return null;
                    return new TopicPdfFileProof{RequestId=e.RequestId,TopicId=e.TopicId,SchoolId=e.SchoolId,Length=e.Length,
                        Id=e.Id,FolderId=e.FolderId,MimeType=PracticeInstructionUpload.PdfMimeType,MarkerRole=TopicPdfPolicy.MarkerRole,
                        Sha256=(byte[])e.Sha256.Clone(),ExactParent=true,OwnedByMe=true,OwnerOnly=true,NonShared=true,NotTrashed=true,WritersCannotShare=true};
                }
            }
            catch(Exception){return null;}
        }
    }
}
