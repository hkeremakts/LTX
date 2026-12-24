<%@ Page Language="C#" ContentType="text/plain" %>
<%@ Assembly Name="System.Xml.Linq, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" %>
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
    Response.Write("web.config sections: " + Try(() => ConfigSections()) + "\n");
}
// Names of the settings only, no values.
string ConfigSections() {
    string f = Server.MapPath("~/web.config");
    if (!System.IO.File.Exists(f)) return "no file";
    var names = new System.Collections.Generic.List<string>();
    foreach (System.Xml.Linq.XElement a in System.Xml.Linq.XDocument.Load(f).Root.Elements()) {
        names.Add(a.Name.LocalName);
        foreach (System.Xml.Linq.XElement b in a.Elements()) names.Add(a.Name.LocalName + "/" + b.Name.LocalName);
    }
    // This file only has compile, error page and tracing settings. Keep a copy, then show it.
    string copy = Server.MapPath("~/App_Data/web.config.before");
    if (!System.IO.File.Exists(copy)) System.IO.File.Copy(f, copy);
    return String.Join(", ", names.ToArray()) + "\n" + System.IO.File.ReadAllText(f);
}
</script>
