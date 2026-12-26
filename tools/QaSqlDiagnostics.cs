using System;
using System.Data.SqlClient;
using System.IO;
using System.Reflection;
using System.Xml;
internal static class QaSqlDiagnostics {
    const string Catalog = "nhtuymh5_test_ai";
    static int Main(string[] args) {
        string stage = "arguments";
        try {
            if(args.Length != 1 || !Path.IsPathRooted(args[0]) ||
                !String.Equals(Path.GetFileName(args[0]),"connectionStrings.config",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            stage="QA connection file";
            var doc=new XmlDocument { XmlResolver=null };
            using(var reader=XmlReader.Create(args[0],new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null })) doc.Load(reader);
            var entries=doc.SelectNodes("/connectionStrings/add");
            if(entries==null || entries.Count!=1) throw new InvalidOperationException();
            var add=(XmlElement)entries[0];
            if(add.GetAttribute("name")!="ItExamDbConnection" || add.GetAttribute("providerName")!="System.Data.SqlClient") throw new InvalidOperationException();
            var b=new SqlConnectionStringBuilder(add.GetAttribute("connectionString"));
            if(b.InitialCatalog!=Catalog || String.IsNullOrWhiteSpace(b.DataSource) || b.IntegratedSecurity ||
                String.IsNullOrWhiteSpace(b.UserID)||String.IsNullOrWhiteSpace(b.Password)||
                !String.IsNullOrEmpty(b.AttachDBFilename)||!String.IsNullOrEmpty(b.FailoverPartner)||b.PersistSecurityInfo)
                throw new InvalidOperationException();
            b.ConnectTimeout=10;b.Pooling=false;b.ApplicationName="ITExam QA read-only diagnostics";
            stage="open restricted QA SQL";
            using(var conn=new SqlConnection(b.ConnectionString)) {
                conn.Open(); stage="verify actual catalog";
                using(var cmd=conn.CreateCommand()){cmd.CommandText="SELECT DB_NAME()";cmd.CommandTimeout=10;if(Convert.ToString(cmd.ExecuteScalar())!=Catalog)throw new InvalidOperationException();}
                stage="fixed metadata query";string sql;
                using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("ITExam.QaDiagnostics.sql"))
                using(var reader=new StreamReader(s))sql=reader.ReadToEnd();
                using(var cmd=conn.CreateCommand()){
                    cmd.CommandText=sql;cmd.CommandTimeout=60;
                    using(var reader=cmd.ExecuteReader()){
                        int sets=0;
                        do {
                            if(reader.FieldCount==0)continue;
                            Console.WriteLine("RESULT "+(++sets));
                            for(int i=0;i<reader.FieldCount;i++){if(i>0)Console.Write("\t");Console.Write(reader.GetName(i));}
                            Console.WriteLine();int rows=0;
                            while(reader.Read()){
                                if(++rows>1000)throw new InvalidOperationException();
                                for(int i=0;i<reader.FieldCount;i++){if(i>0)Console.Write("\t");Console.Write(Convert.ToString(reader.GetValue(i)).Replace("\t"," ").Replace("\r"," ").Replace("\n"," "));}
                                Console.WriteLine();
                            }
                        }while(reader.NextResult());
                    }
                }
            }
            Console.WriteLine("PASS: fixed read-only QA diagnosis; no database changes.");return 0;
        }catch(Exception ex){Console.Error.WriteLine("Diagnostic stopped at "+stage+" ("+ex.GetType().Name+").");return 1;}
    }
}
