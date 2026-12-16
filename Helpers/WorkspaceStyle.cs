using System;
using System.IO;
using System.Security;
using System.Web.Hosting;
using System.Xml;
using System.Xml.Linq;

namespace itexam_v2.Helpers
{
    /// <summary>Allow-listed visual styles only; configuration never becomes a file path.</summary>
    public static class WorkspaceStyle
    {
        public const string Classic = "classic";
        public const string Midnight = "midnight";

        public static string Current
        {
            get
            {
                // Resolve once per request in the layout. Read afresh so editing config.xml
                // takes effect on the next page without an application restart.
                return Read(HostingEnvironment.MapPath("~/App_Data/config.xml"));
            }
        }

        public static string Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return Classic;
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 16384
                };
                using (var reader = XmlReader.Create(path, settings))
                {
                    var root = XDocument.Load(reader).Root;
                    if (root == null || root.Name != "cau_hinh") return Classic;
                    var style = ((string)root.Element("phong_cach") ?? "").Trim();
                    return string.Equals(style, Midnight, StringComparison.OrdinalIgnoreCase)
                        ? Midnight : Classic;
                }
            }
            catch (IOException) { return Classic; }
            catch (UnauthorizedAccessException) { return Classic; }
            catch (SecurityException) { return Classic; }
            catch (XmlException) { return Classic; }
        }
    }
}
