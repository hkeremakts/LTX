<%@ WebHandler Language="C#" Class="LatexTest" %>
<%@ Assembly Name="System.IO.Compression, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" %>
<%@ Assembly Name="System.IO.Compression.FileSystem, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" %>
// Temporary host test. Takes no input. Runs once: fetches fixed releases of two
// LaTeX distributions (Tectonic and TinyTeX), checks their SHA-256 and builds a fixed
// document twice with each. Then it allows WebSockets in web.config, keeping a copy.
// Later requests only show the stored result.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web;

public class LatexTest : IHttpHandler {
    const string Url = "https://github.com/tectonic-typesetting/tectonic/releases/download/tectonic%400.17.0/tectonic-0.17.0-x86_64-pc-windows-msvc.zip";
    const string Sha = "f61ce51f0b0ade1015b7de7ef368541c5424e9756ecbd0d7af97d6d48030845f";
    const string TinyUrl = "https://github.com/rstudio/tinytex-releases/releases/download/v2026.12.04/TinyTeX-1-windows-v2026.12.04.exe";
    const string TinySha = "2b2293bfbdf03557b5a680f32a6aaee7f35ec9653a776c4e215522b83155e8c0";
    const string Tex = @"\documentclass{article}
\usepackage{amsmath,geometry,hyperref}
\begin{document}
\section{Test}\label{s}
Türkçe: ğüşıöç ĞÜŞİÖÇ. See section~\ref{s}.
\begin{equation} \int_0^1 x^2\,dx = \frac13 \end{equation}
\end{document}
";
    public bool IsReusable { get { return false; } }

    public void ProcessRequest(HttpContext context) {
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Cache.SetCacheability(HttpCacheability.NoCache);
        string root = context.Server.MapPath("~/App_Data/ltx-probe2");
        string status = Path.Combine(root, "status.txt");
        try {
            Directory.CreateDirectory(root);
            bool first = false;
            try { using (new FileStream(status, FileMode.CreateNew)) { first = true; } } catch (IOException) { }
            if (first) {
                var thread = new Thread(() => Run(root, status));
                thread.IsBackground = true;
                thread.Start();
                context.Response.Write("started\n");
                return;
            }
            using (var f = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var r = new StreamReader(f)) context.Response.Write(r.ReadToEnd());
        } catch (Exception e) {
            context.Response.Write("failed: " + e.GetType().Name + "\n");
        }
    }

    static void Run(string root, string status) {
        Action<string> log = s => File.AppendAllText(status, s.Replace(root, "<dir>") + "\n");
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        Step("old test folder", log, () => {
            string old = Path.Combine(Path.GetDirectoryName(root), "ltx-probe");
            if (Directory.Exists(old)) Directory.Delete(old, true);
        });
        File.WriteAllText(Path.Combine(root, "main.tex"), Tex, new UTF8Encoding(false));
        Step("tectonic", log, () => {
            string zip = Path.Combine(root, "t.zip");
            Fetch(Url, Sha, zip, log);
            ZipFile.ExtractToDirectory(zip, Path.Combine(root, "bin"));
            File.Delete(zip);
            Directory.CreateDirectory(Path.Combine(root, "home", "AppData", "Roaming"));
            Directory.CreateDirectory(Path.Combine(root, "home", "AppData", "Local"));
            for (int i = 1; i <= 2; i++)
                Exec(root, "tectonic build " + i, Path.Combine(root, "bin", "tectonic.exe"), "-X compile --untrusted main.tex", true, log);
        });
        Step("tinytex", log, () => {
            string exe = Path.Combine(root, "tinytex.exe");
            Fetch(TinyUrl, TinySha, exe, log);
            Exec(root, "tinytex unpack", exe, "-y", false, log);
            File.Delete(exe);
            string bin = Path.Combine(root, "TinyTeX", "bin", "windows", "pdflatex.exe");
            log("pdflatex found: " + File.Exists(bin));
            File.WriteAllText(Path.Combine(root, "main.tex"), Tex.Replace("{article}", "{article}\n\\usepackage[T1]{fontenc}\\usepackage{lmodern}"), new UTF8Encoding(false));
            for (int i = 1; i <= 2; i++)
                Exec(root, "pdflatex build " + i, bin, "-interaction=nonstopmode -halt-on-error -no-shell-escape main.tex", true, log);
        });
        log("finished");
        Step("allow websockets", log, () => {
            string f = HttpRuntime.AppDomainAppPath + "web.config";
            var doc = new System.Xml.XmlDocument();
            doc.PreserveWhitespace = true;
            doc.Load(f);
            var web = doc.SelectSingleNode("/configuration/system.web");
            if (web == null || web.SelectSingleNode("httpRuntime") != null) { log("web.config left as it is"); return; }
            File.Copy(f, Path.Combine(root, "web.config.before"));
            var node = doc.CreateElement("httpRuntime");
            node.SetAttribute("targetFramework", "4.5");
            web.AppendChild(node);
            doc.Save(f);
        });
    }

    static void Step(string name, Action<string> log, Action work) {
        var clock = Stopwatch.StartNew();
        try { work(); log(name + ": done, " + clock.ElapsedMilliseconds + " ms"); }
        catch (Exception e) { log(name + ": failed, " + e.GetType().Name + ": " + e.Message); }
    }

    static void Fetch(string url, string expected, string file, Action<string> log) {
        using (var web = new WebClient()) web.DownloadFile(url, file);
        string hash;
        using (var sha = SHA256.Create()) using (var f = File.OpenRead(file))
            hash = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        if (hash != expected) { File.Delete(file); throw new InvalidDataException("wrong checksum"); }
        log("download: ok");
    }

    static void Exec(string root, string name, string exe, string args, bool wantPdf, Action<string> log) {
        string pdf = Path.Combine(root, "main.pdf"), home = Path.Combine(root, "home");
        File.Delete(pdf);
        var info = new ProcessStartInfo(exe, args);
        info.WorkingDirectory = root;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.EnvironmentVariables["TECTONIC_CACHE_DIR"] = Path.Combine(root, "cache");
        info.EnvironmentVariables["USERPROFILE"] = home;
        info.EnvironmentVariables["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
        info.EnvironmentVariables["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
        var text = new StringBuilder();
        DataReceivedEventHandler add = (s, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
        var clock = Stopwatch.StartNew();
        using (var p = new Process()) {
            p.StartInfo = info;
            p.OutputDataReceived += add;
            p.ErrorDataReceived += add;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(180000)) {
                try { p.Kill(); } catch (Exception) { }
                log(name + ": stopped after 180 s");
            } else {
                p.WaitForExit();
                log(name + ": exit " + p.ExitCode + ", " + clock.ElapsedMilliseconds + " ms"
                    + (!wantPdf ? "" : File.Exists(pdf) ? ", pdf " + new FileInfo(pdf).Length + " bytes" : ", pdf missing"));
            }
        }
        lock (text) {
            string t = text.ToString().Trim();
            log("    " + (t.Length > 500 ? t.Substring(t.Length - 500) : t).Replace("\n", "\n    "));
        }
    }
}
