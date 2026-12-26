using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Google.Apis.Http;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture,NonParallelizable]
    public sealed class GoogleTopicPdfStagingTests
    {
        private const string OwnerMail="synthetic-owner@example.invalid",OwnerId="synthetic-owner-permission",
            Root="synthetic-my-root",School="synthetic-school",Folder="synthetic-template",FileId="synthetic-allocated-pdf";
        private const int SchoolId=17,TopicId=29;
        private static readonly Guid Nonce=new Guid("90d0a832-1be5-41ee-b089-28d35f5aa3b1");
        private static byte[] Pdf(int size=256)
        {
            var b=Enumerable.Repeat((byte)'x',size).ToArray();
            Encoding.ASCII.GetBytes("%PDF-1.4\n").CopyTo(b,0);Encoding.ASCII.GetBytes("\n%%EOF").CopyTo(b,b.Length-6);
            return b;
        }
        private static TopicPdfRead Expected(byte[] bytes=null)
        {
            bytes=bytes??Pdf();
            return new TopicPdfRead{Id=FileId,FolderId=Folder,SchoolId=SchoolId,TopicId=TopicId,RequestId=Nonce,
                SchoolCode="SYN",Length=bytes.Length,Sha256=TopicPdfPolicy.Digest(bytes)};
        }
        private static TopicPdfCreate Upload(byte[] bytes)
        {
            var e=Expected(bytes);return new TopicPdfCreate{Id=e.Id,FolderId=e.FolderId,SchoolId=e.SchoolId,TopicId=e.TopicId,
                SchoolCode=e.SchoolCode,RequestId=e.RequestId,Name="[p29] test.pdf",Sha256=e.Sha256,Bytes=bytes};
        }
        private static string Hex(byte[] b)=>BitConverter.ToString(b).Replace("-","").ToLowerInvariant();
        private static JObject User()=>new JObject{{"permissionId",OwnerId},{"me",true},{"emailAddress",OwnerMail}};
        private static JObject Owner()=>new JObject{{"id",OwnerId},{"type","user"},{"role","owner"},{"emailAddress",OwnerMail},
            {"deleted",false},{"pendingOwner",false}};
        private static JObject Metadata(string id,string parent,bool folder,byte[] bytes)
        {
            var j=new JObject{{"id",id},{"mimeType",folder?GoogleTopicPdfStaging.FolderMime:"application/pdf"},
                {"parents",parent==null?new JArray():new JArray(parent)},{"ownedByMe",true},{"owners",new JArray(User())},
                {"writersCanShare",id==Root},{"trashed",false},{"shared",false},{"version","9"},{"permissionIds",new JArray(OwnerId)}};
            if(!folder)
            {
                j["headRevisionId"]="synthetic-binary-revision";j["size"]=bytes.Length.ToString(CultureInfo.InvariantCulture);
                j["sha256Checksum"]=Hex(TopicPdfPolicy.Digest(bytes));j["isAppAuthorized"]=true;
                j["appProperties"]=new JObject{{GoogleTopicPdfStaging.RequestMarker,Nonce.ToString("N")},
                    {GoogleTopicPdfStaging.RoleMarker,TopicPdfPolicy.MarkerRole},{GoogleTopicPdfStaging.TopicMarker,TopicId.ToString(CultureInfo.InvariantCulture)},
                    {GoogleTopicPdfStaging.SchoolMarker,SchoolId.ToString(CultureInfo.InvariantCulture)},{GoogleTopicPdfStaging.HashMarker,Hex(TopicPdfPolicy.Digest(bytes))}};
            }
            return j;
        }

        private sealed class Lookup : ITopicPdfFolderLookup
        {
            internal int Calls;
            internal Func<int,TopicPdfFolderMapping> Change;
            public Task<TopicPdfFolderMapping> FindExactAsync(int schoolId)
            {
                Calls++;
                return Task.FromResult(Change==null?new TopicPdfFolderMapping{SchoolId=schoolId,SchoolFolder=School,TemplateFolder=Folder}:Change(Calls));
            }
        }

        // No base handler, credentials, network, or real URL open. Every SDK
        // request is answered here or rejected and counted as unexpected.
        private sealed class FakeFactory : Google.Apis.Http.HttpClientFactory
        {
            private readonly Handler _handler;
            internal FakeFactory(Handler handler){_handler=handler;}
            protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args)=>_handler;
        }
        private sealed class Handler : HttpMessageHandler
        {
            internal int InitCalls,PutCalls,GenerateCalls,Unexpected,PermissionCalls,GetCalls,AboutCalls;
            internal byte[] Stored=Pdf();
            internal byte[] Uploaded=>_uploaded.ToArray();
            internal bool MissingFile,MissingChecksum,WrongAbout,UnknownAbout,MalformedAllocation,NoAllocation,RootAllocation,MissingAllocationSpace,WrongAllocationSpace,MissingAllocationKind,WrongAllocationKind,PageSplit;
            internal int InitError,PutError;
            internal bool PutLost;
            internal Func<string,int,JObject,JObject> ChangeMetadata;
            internal Func<string,string,JObject> ChangePermissions;
            internal JObject CreateMetadata;
            internal readonly List<string> PermissionTokens=new List<string>();
            private readonly Dictionary<string,int> _visits=new Dictionary<string,int>();
            private readonly MemoryStream _uploaded=new MemoryStream();
            internal readonly List<string> Requests=new List<string>();
            private static HttpResponseMessage Reply(int status,JObject j=null)
            {
                return new HttpResponseMessage((HttpStatusCode)status){Content=new StringContent((j??new JObject()).ToString(Formatting.None),Encoding.UTF8,"application/json")};
            }
            private static HttpResponseMessage Error(int status)=>Reply(status,new JObject{{"error",new JObject{{"code",status},{"message","synthetic only"},
                {"errors",new JArray(new JObject{{"reason",status==429||status==403?"rateLimitExceeded":"synthetic"}})}}}});
            private static async Task<string> Body(HttpContent content)
            {
                var bytes=await content.ReadAsByteArrayAsync();
                if(!content.Headers.ContentEncoding.Contains("gzip"))return Encoding.UTF8.GetString(bytes);
                using(var ms=new MemoryStream(bytes))using(var gzip=new GZipStream(ms,CompressionMode.Decompress))
                using(var reader=new StreamReader(gzip,Encoding.UTF8))return await reader.ReadToEndAsync();
            }
            private HttpResponseMessage Deny()
            {Unexpected++;TestContext.WriteLine("Mock SDK diagnostic: status=400 reject=unexpected-mock-request");return Error(400);}

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
            {
                var uri=req.RequestUri;
                if(uri==null||uri.Scheme!="https"||uri.Host!="www.googleapis.com"||req.Headers.Authorization!=null)
                {TestContext.WriteLine("Mock SDK diagnostic: reject=transport-guard");return Deny();}
                string path=uri.AbsolutePath;var query=HttpUtility.ParseQueryString(uri.Query);
                string category=path=="/drive/v3/files/generateIds"?"generateIds":path=="/drive/v3/about"?"about":
                    path.EndsWith("/permissions",StringComparison.Ordinal)?"permissions":path.StartsWith("/drive/v3/files/",StringComparison.Ordinal)?"file":
                    path=="/upload/drive/v3/files"?"upload":"other";
                string method=req.Method==HttpMethod.Get?"GET":req.Method==HttpMethod.Post?"POST":req.Method==HttpMethod.Put?"PUT":"other";
                if(category=="generateIds"||category=="other")
                {
                    string count=query["count"]==null?"missing":query["count"]=="1"?"1":"other";
                    string space=query["space"]==null?"missing":query["space"]=="drive"?"drive":query["space"]=="appDataFolder"?"appDataFolder":"other";
                    TestContext.WriteLine("Mock SDK allocation diagnostic: method="+method+" category="+category+" count="+count+" space="+space);
                }
                Requests.Add(req.Method.Method+" "+path);
                if(req.Method==HttpMethod.Get&&path=="/drive/v3/about")
                {
                    AboutCalls++;
                    if(query["fields"]!="user(permissionId,me,emailAddress)")return Deny();
                    if(UnknownAbout)return Reply(200,new JObject());
                    var user=User();if(WrongAbout)user["emailAddress"]="wrong@example.invalid";
                    return Reply(200,new JObject{{"user",user}});
                }
                if(req.Method==HttpMethod.Get&&path=="/drive/v3/files/generateIds")
                {
                    GenerateCalls++;
                    // The SDK omits parameters equal to the documented defaults:
                    // space defaults to drive; type defaults to files.
                    if(query["count"]!="1"||(query["space"]!=null&&query["space"]!="drive")||
                        (query["type"]!=null&&query["type"]!="files")||query["fields"]!="ids,space,kind")
                    {TestContext.WriteLine("Mock SDK allocation diagnostic: reject=count-space-type-fields");return Deny();}
                    var response=new JObject{{"ids",NoAllocation?new JArray():MalformedAllocation?new JArray("root","other-id"):new JArray(RootAllocation?"root":FileId)}};
                    if(!MissingAllocationSpace)response["space"]=WrongAllocationSpace?"appDataFolder":"drive";
                    if(!MissingAllocationKind)response["kind"]=WrongAllocationKind?"other":"drive#generatedIds";
                    TestContext.WriteLine("Mock SDK allocation diagnostic: status=200 response=ids-array kind="+
                        (MissingAllocationKind?"missing":WrongAllocationKind?"other":"drive#generatedIds")+" space="+
                        (MissingAllocationSpace?"missing":WrongAllocationSpace?"appDataFolder":"drive")+" synthetic-length="+(NoAllocation?"0":MalformedAllocation?"2":"1"));
                    return Reply(200,response);
                }
                if(req.Method==HttpMethod.Get&&path.StartsWith("/drive/v3/files/",StringComparison.Ordinal)&&path.EndsWith("/permissions",StringComparison.Ordinal))
                {
                    PermissionCalls++;
                    string id=path.Substring("/drive/v3/files/".Length);id=id.Substring(0,id.Length-"/permissions".Length);
                    if(query["includePermissionsForView"]!="published"||query["pageSize"]!="100"||
                        !query["fields"].Contains("permissionDetails(permissionType,role,inherited,inheritedFrom)")||
                        !query["fields"].Contains("pendingOwner,view,expirationTime"))return Deny();
                    if(query["useDomainAdminAccess"]=="true"||query["supportsAllDrives"]=="true")return Deny();
                    if(id!=Root&&id!=School&&id!=Folder&&id!=FileId)return Deny();
                    string page=query["pageToken"];PermissionTokens.Add(id+":"+page);
                    if(ChangePermissions!=null){var changed=ChangePermissions(id,page);if(changed!=null)return Reply(200,changed);}
                    if(PageSplit&&id==Folder&&string.IsNullOrEmpty(page))return Reply(200,new JObject{{"permissions",new JArray()},{"nextPageToken","page2"}});
                    if(!string.IsNullOrEmpty(page)&&page!="page2")return Deny();
                    return Reply(200,new JObject{{"permissions",new JArray(Owner())}});
                }
                if(req.Method==HttpMethod.Get&&path.StartsWith("/drive/v3/files/",StringComparison.Ordinal))
                {
                    GetCalls++;
                    string id=path.Substring("/drive/v3/files/".Length);
                    if(query["supportsAllDrives"]=="true"||!query["fields"].Contains("sha256Checksum")||
                        !query["fields"].Contains("owners(permissionId,me,emailAddress)")||!query["fields"].Contains("headRevisionId"))return Deny();
                    if(id=="root")id=Root;
                    JObject j;
                    if(id==Root)j=Metadata(Root,null,true,null);
                    else if(id==School)j=Metadata(School,Root,true,null);
                    else if(id==Folder)j=Metadata(Folder,School,true,null);
                    else if(id==FileId){if(MissingFile)return Error(404);j=Metadata(FileId,Folder,false,Stored);if(MissingChecksum)j.Remove("sha256Checksum");}
                    else return Deny();
                    _visits.TryGetValue(id,out var visit);_visits[id]=++visit;
                    if(ChangeMetadata!=null)j=ChangeMetadata(id,visit,j);
                    return Reply(200,j);
                }
                if(req.Method==HttpMethod.Post&&path=="/upload/drive/v3/files")
                {
                    InitCalls++;
                    if(query["uploadType"]!="resumable"||query["ignoreDefaultVisibility"]!="true"||query["fields"]!="id"||
                        query["supportsAllDrives"]=="true")return Deny();
                    CreateMetadata=JObject.Parse(await Body(req.Content));
                    if(InitError!=0)return Error(InitError);
                    var result=Reply(200);result.Headers.Location=new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic-only");
                    return result;
                }
                if(req.Method==HttpMethod.Put&&path=="/upload/drive/v3/files"&&query["upload_id"]=="synthetic-only")
                {
                    PutCalls++;
                    if(PutLost)throw new IOException("synthetic connection loss");
                    if(PutError!=0)return Error(PutError);
                    var range=req.Content.Headers.ContentRange;
                    if(range==null||!range.From.HasValue||!range.To.HasValue||!range.Length.HasValue||range.From.Value!=_uploaded.Length)return Deny();
                    byte[] chunk=await req.Content.ReadAsByteArrayAsync();
                    if(chunk.LongLength!=range.To.Value-range.From.Value+1)return Deny();
                    _uploaded.Write(chunk,0,chunk.Length);
                    if(_uploaded.Length<range.Length.Value)
                    {
                        var more=Reply(308);more.Headers.TryAddWithoutValidation("Range","bytes=0-"+(_uploaded.Length-1).ToString(CultureInfo.InvariantCulture));
                        return more;
                    }
                    if(_uploaded.Length!=range.Length.Value)return Deny();
                    Stored=_uploaded.ToArray();return Reply(200,new JObject{{"id",FileId}});
                }
                // No method for folder provisioning, ACL writes, update/copy or deletion.
                return Deny();
            }
        }

        private static GoogleTopicPdfStaging Service(Handler h,Lookup lookup=null)=>new GoogleTopicPdfStaging(lookup??new Lookup(),new FakeFactory(h),OwnerMail);
        private static void Clean(Handler h){Assert.That(h.Unexpected,Is.Zero,"SDK emitted an unexpected HTTP method/path/field/auth/redirect.");}
        private static async Task NoFolder(Handler h,Lookup lookup=null)
        {using(var svc=Service(h,lookup))Assert.That(await svc.FindExistingFolderAsync(SchoolId,"SYN"),Is.Null);Assert.That(h.InitCalls,Is.Zero);Clean(h);}
        private static async Task NoRead(Handler h)
        {using(var svc=Service(h))Assert.That(await svc.ReadExactAsync(Expected()),Is.Null);Assert.That(h.InitCalls,Is.Zero);Assert.That(h.PutCalls,Is.Zero);Clean(h);}

        [Test]
        public async Task OfflineExactTopicPdfSdkCreateReadbackScopeAndNoResubmission()
        {
            var h=new Handler{PageSplit=true};var lookup=new Lookup();
            using(var svc=Service(h,lookup))
            {
                var folder=await svc.FindExistingFolderAsync(SchoolId,"SYN");
                Assert.That(folder,Is.Not.Null);Assert.That(folder.Id,Is.EqualTo(Folder));Assert.That(folder.OwnerOnly,Is.True);
                Assert.That(h.PermissionTokens,Does.Contain(Folder+":page2"));
                string allocated;
                try { allocated=await svc.AllocateIdAsync(); }
                finally { TestContext.WriteLine("Mock SDK allocation diagnostic: recognized="+h.GenerateCalls+" unexpected="+h.Unexpected); }
                Assert.That(allocated,Is.EqualTo(FileId));Assert.That(h.GenerateCalls,Is.EqualTo(1));
                byte[] bytes=Pdf(5*1024*1024+37);var upload=Upload(bytes);
                await svc.CreateIfAbsentAsync(upload);
                Assert.That(h.InitCalls,Is.EqualTo(1));Assert.That(h.PutCalls,Is.EqualTo(2));
                Assert.That(h.Uploaded,Is.EqualTo(bytes));
                var m=h.CreateMetadata;Assert.That((string)m["id"],Is.EqualTo(FileId));Assert.That((string)m["name"],Is.EqualTo("[p29] test.pdf"));
                Assert.That((string)m["mimeType"],Is.EqualTo("application/pdf"));Assert.That((bool)m["writersCanShare"],Is.False);
                Assert.That(m["parents"].Values<string>().ToArray(),Is.EqualTo(new[]{Folder}));
                var markers=(JObject)m["appProperties"];Assert.That(markers.Count,Is.EqualTo(5));
                Assert.That((string)markers[GoogleTopicPdfStaging.RequestMarker],Is.EqualTo(Nonce.ToString("N")));
                Assert.That((string)markers[GoogleTopicPdfStaging.RoleMarker],Is.EqualTo("topic-instruction-pdf"));
                Assert.That((string)markers[GoogleTopicPdfStaging.TopicMarker],Is.EqualTo("29"));
                Assert.That((string)markers[GoogleTopicPdfStaging.SchoolMarker],Is.EqualTo("17"));
                Assert.That((string)markers[GoogleTopicPdfStaging.HashMarker],Is.EqualTo(Hex(TopicPdfPolicy.Digest(bytes))));
                var proof=await svc.ReadExactAsync(Expected(bytes));Assert.That(proof,Is.Not.Null);
                Assert.That(TopicPdfPolicy.File(proof,Nonce,TopicId,SchoolId,FileId,Folder,bytes.Length,TopicPdfPolicy.Digest(bytes)),Is.True);
                Assert.That(h.InitCalls,Is.EqualTo(1));Assert.That(h.PutCalls,Is.EqualTo(2));
            }
            Clean(h);Assert.That(lookup.Calls,Is.GreaterThanOrEqualTo(8));
            // Scope mapping/ancestor failure. No automatic folder provision/write.
            await NoFolder(new Handler(),new Lookup{Change=_=>null});
            await NoFolder(new Handler(),new Lookup{Change=_=>new TopicPdfFolderMapping{SchoolId=SchoolId,SchoolFolder=School,TemplateFolder=School}});
            await NoFolder(new Handler(),new Lookup{Change=i=>new TopicPdfFolderMapping{SchoolId=SchoolId,SchoolFolder=School,TemplateFolder=i==1?Folder:"other-folder"}});
            await NoFolder(new Handler{WrongAbout=true});await NoFolder(new Handler{UnknownAbout=true});
            foreach(var fault in new Action<JObject>[]{
                j=>j["parents"]=new JArray("wrong-parent"),j=>j["parents"]=new JArray(Root,"extra"),j=>j["mimeType"]="application/pdf",
                j=>j["ownedByMe"]=false,j=>j["shared"]=true,j=>j["driveId"]="synthetic-shared",j=>j["trashed"]=true,
                j=>j["writersCanShare"]=true,j=>j.Remove("version"),j=>j["owners"]=new JArray(),
                j=>j["owners"][0]["permissionId"]="wrong-owner",j=>j["permissionIds"]=new JArray("unknown-id")})
                await NoFolder(new Handler{ChangeMetadata=(id,_,j)=>{if(id==School)fault(j);return j;}});
            await NoFolder(new Handler{ChangeMetadata=(id,i,j)=>{if(id==Root&&i>1)j["version"]="10";return j;}});
            await NoFolder(new Handler{ChangePermissions=(id,page)=>id==Root?new JObject():null});
            foreach(var fault in new Action<JObject>[]{
                p=>p["id"]="unknown-owner",p=>p["role"]="reader",p=>p["role"]="writer",p=>p["type"]="anyone",p=>p["type"]="group",p=>p["type"]="domain",
                p=>p["pendingOwner"]=true,p=>p["deleted"]=true,p=>p["view"]="published",p=>p["view"]="metadata",
                p=>p["expirationTime"]="2027-01-01T00:00:00Z",
                p=>p["permissionDetails"]=new JArray(new JObject{{"permissionType","file"},{"role","owner"},{"inherited",true}}),
                p=>p["permissionDetails"]=new JArray(new JObject{{"permissionType","file"},{"role","owner"}}),
                p=>p["permissionDetails"]=new JArray(new JObject{{"permissionType","file"},{"role","writer"},{"inherited",false}})})
                await NoFolder(new Handler{ChangePermissions=(id,page)=>{
                    if(id!=Folder)return null;var owner=Owner();fault(owner);return new JObject{{"permissions",new JArray(owner)}};}});
            var paged=new Handler{ChangePermissions=(id,page)=>id!=Folder?null:string.IsNullOrEmpty(page)?
                new JObject{{"permissions",new JArray(Owner())},{"nextPageToken","late"}}:
                new JObject{{"permissions",new JArray(new JObject{{"id","late-extra"},{"type","anyone"},{"role","reader"}})}}};
            await NoFolder(paged);Assert.That(paged.PermissionTokens,Does.Contain(Folder+":late"));
            var looping=new Handler{ChangePermissions=(id,page)=>id==Folder?new JObject{{"permissions",new JArray()},{"nextPageToken","loop"}}:null};
            await NoFolder(looping);Assert.That(looping.PermissionTokens.Count(x=>x==Folder+":loop"),Is.EqualTo(1));

            // Configurable handler and SDK must not initiate another write after
            // unknown/failed upload. No app-level retry or fallback network.
            foreach(int status in new[]{403,409,429,500,503})
            {
                h=new Handler{InitError=status};
                using(var svc=Service(h))Assert.ThrowsAsync<IOException>(async()=>await svc.CreateIfAbsentAsync(Upload(Pdf())));
                Assert.That(h.InitCalls,Is.EqualTo(1));Assert.That(h.PutCalls,Is.Zero);Clean(h);
                h=new Handler{PutError=status};
                using(var svc=Service(h))Assert.ThrowsAsync<IOException>(async()=>await svc.CreateIfAbsentAsync(Upload(Pdf())));
                Assert.That(h.InitCalls,Is.EqualTo(1));Assert.That(h.PutCalls,Is.EqualTo(1));Clean(h);
            }
            h=new Handler{PutLost=true};
            using(var svc=Service(h))Assert.ThrowsAsync<IOException>(async()=>await svc.CreateIfAbsentAsync(Upload(Pdf())));
            Assert.That(h.InitCalls,Is.EqualTo(1));Assert.That(h.PutCalls,Is.EqualTo(1));Clean(h);
            h=new Handler{ChangeMetadata=(id,_,j)=>{if(id==Folder)j["shared"]=true;return j;}};
            using(var svc=Service(h))Assert.ThrowsAsync<IOException>(async()=>await svc.CreateIfAbsentAsync(Upload(Pdf())));
            Assert.That(h.InitCalls+h.PutCalls,Is.Zero);Clean(h);
            foreach(var invalid in new[]{new Handler{MalformedAllocation=true},new Handler{NoAllocation=true},new Handler{RootAllocation=true},
                new Handler{MissingAllocationSpace=true},new Handler{WrongAllocationSpace=true},new Handler{MissingAllocationKind=true},new Handler{WrongAllocationKind=true}})
            {using(var svc=Service(invalid))Assert.ThrowsAsync<IOException>(async()=>await svc.AllocateIdAsync());Assert.That(invalid.GenerateCalls,Is.EqualTo(1));Clean(invalid);}

            await NoRead(new Handler{MissingFile=true});await NoRead(new Handler{MissingChecksum=true});
            foreach(var fault in new Action<JObject>[]{
                j=>j["id"]="unexpected-id",j=>j["parents"]=new JArray("wrong-folder"),j=>j["parents"]=new JArray(Folder,"other"),
                j=>j["mimeType"]="image/png",j=>j["ownedByMe"]=false,j=>j["writersCanShare"]=true,j=>j["shared"]=true,
                j=>j["driveId"]="shared-drive",j=>j["trashed"]=true,j=>j.Remove("headRevisionId"),j=>j.Remove("version"),j=>j["isAppAuthorized"]=false,
                j=>j["size"]="1",j=>j["sha256Checksum"]=new string('0',64),j=>j["sha256Checksum"]="bad",
                j=>j["appProperties"][GoogleTopicPdfStaging.RequestMarker]="wrong",
                j=>j["appProperties"][GoogleTopicPdfStaging.RoleMarker]="wrong",j=>j["appProperties"][GoogleTopicPdfStaging.TopicMarker]="999",
                j=>j["appProperties"][GoogleTopicPdfStaging.SchoolMarker]="999",j=>j["appProperties"][GoogleTopicPdfStaging.HashMarker]="wrong",
                j=>j.Remove("appProperties"),j=>j["appProperties"]["unexpected"]="wrong"})
                await NoRead(new Handler{ChangeMetadata=(id,_,j)=>{if(id==FileId)fault(j);return j;}});
            await NoRead(new Handler{ChangeMetadata=(id,i,j)=>{if(id==FileId&&i==2)j["headRevisionId"]="different";return j;}});
            await NoRead(new Handler{ChangeMetadata=(id,i,j)=>{if(id==FileId&&i>=2)j["version"]="10";return j;}});
            await NoRead(new Handler{ChangeMetadata=(id,i,j)=>{if(id==School&&i>=4)j["version"]="10";return j;}});
            await NoRead(new Handler{ChangePermissions=(id,page)=>id==FileId?new JObject{{"permissions",new JArray(Owner(),
                new JObject{{"id","inherited-reader"},{"type","user"},{"role","reader"},{"permissionDetails",new JArray(new JObject{{"role","reader"},{"inherited",true}})}})}}:null});
            TestContext.WriteLine("Offline PDF SDK: exact generated binary ID, one resumable init and same-session chunks, typed marker/checksum+parent/version/owner proof; all permissions pages, inherited/unknown/alias/drift faults HOLD; 403/409/429/5xx/loss no resubmission; no actual HTTP, credentials, provision, update/delete/ACL write.");
        }
    }
}
