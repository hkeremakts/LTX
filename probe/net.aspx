<%@ Page Language="C#" ContentType="text/plain" %>
<%@ Import Namespace="System.IO" %>
<script runat="server">
// Temporary host test. Takes no input. Removes the files of the LaTeX test and
// says whether ASP.NET Core can be used.
void Page_Load(object sender, EventArgs e) {
    Response.Cache.SetCacheability(HttpCacheability.NoCache);
    try {
        string old = Server.MapPath("~/App_Data/ltx-probe2");
        if (Directory.Exists(old)) Directory.Delete(old, true);
        Response.Write("test files removed: " + !Directory.Exists(old) + "\n");
    } catch (Exception x) { Response.Write("test files removed: no (" + x.GetType().Name + ")\n"); }
    string pf = Environment.GetEnvironmentVariable("ProgramW6432") ?? @"C:\Program Files";
    Response.Write("asp.net core module: " + File.Exists(pf + @"\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll") + "\n");
    foreach (string n in new[] { "Microsoft.AspNetCore.App", "Microsoft.NETCore.App" }) {
        try {
            var names = new System.Collections.Generic.List<string>();
            foreach (string d in Directory.GetDirectories(pf + @"\dotnet\shared\" + n)) names.Add(Path.GetFileName(d));
            Response.Write(n + ": " + String.Join(", ", names.ToArray()) + "\n");
        } catch (Exception x) { Response.Write(n + ": " + x.GetType().Name + "\n"); }
    }
    Response.Write("node: " + File.Exists(pf + @"\nodejs\node.exe") + "\n");
    Response.Write("processors: " + Environment.ProcessorCount + "\n");
}
</script>
