<%@ Page Language="C#" ContentType="text/plain" %>
<script runat="server">
// Temporary host test. Takes no input and runs one fixed, harmless command.
string Try(Func<string> test) {
    try { return test(); } catch (Exception e) { return "no (" + e.GetType().Name + ")"; }
}
string StartProgram() {
    var info = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c echo hello");
    info.UseShellExecute = false;
    info.RedirectStandardOutput = true;
    info.CreateNoWindow = true;
    using (var p = System.Diagnostics.Process.Start(info)) {
        string text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(5000);
        return text == "hello" ? "yes" : "no";
    }
}
string WriteTemp() {
    string f = System.IO.Path.GetTempFileName();
    System.IO.File.Delete(f);
    return "yes";
}
void Page_Load(object sender, EventArgs e) {
    Response.Cache.SetCacheability(HttpCacheability.NoCache);
    Response.Write("asp.net: yes, " + Environment.Version.Major + "." + Environment.Version.Minor + "\n");
    Response.Write("64-bit: " + (IntPtr.Size == 8 ? "yes" : "no") + "\n");
    Response.Write("start a program: " + Try(() => StartProgram()) + "\n");
    Response.Write("write temporary files: " + Try(() => WriteTemp()) + "\n");
    Response.Write("websocket module: " + Try(() => HttpRuntime.IISVersion != null && HttpContext.Current.ApplicationInstance.Modules != null
        && !String.IsNullOrEmpty(Request.ServerVariables["WEBSOCKET_VERSION"]) ? "yes" : "no") + "\n");
}
</script>
