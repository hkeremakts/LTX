<%@ WebHandler Language="C#" Class="LatexTest" %>
<%@ Assembly Name="System.IO.Compression, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" %>
<%@ Assembly Name="System.IO.Compression.FileSystem, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" %>
// Temporary host test. Takes no input. Runs once: fetches one fixed release of
// Tectonic (a LaTeX engine), checks its SHA-256 and builds a fixed document twice.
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
        string root = context.Server.MapPath("~/App_Data/ltx-probe");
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
        try {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            string zip = Path.Combine(root, "t.zip"), bin = Path.Combine(root, "bin");
            var clock = Stopwatch.StartNew();
            using (var web = new WebClient()) web.DownloadFile(Url, zip);
            log("download: ok, " + clock.ElapsedMilliseconds + " ms");
            string hash;
            using (var sha = SHA256.Create()) using (var f = File.OpenRead(zip))
                hash = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
            if (hash != Sha) { log("checksum: wrong, stopped"); return; }
            ZipFile.ExtractToDirectory(zip, bin);
            File.Delete(zip);
            log("unpack: ok");
            string tex = Path.Combine(root, "main.tex");
            File.WriteAllText(tex, Tex, new UTF8Encoding(false));
            for (int i = 1; i <= 2; i++) Build(root, i, log);
        } catch (Exception e) {
            log("failed: " + e.GetType().Name + ": " + e.Message);
        }
        log("finished");
    }

    static void Build(string root, int number, Action<string> log) {
        string pdf = Path.Combine(root, "main.pdf");
        File.Delete(pdf);
        var info = new ProcessStartInfo(Path.Combine(root, "bin", "tectonic.exe"), "-X compile --untrusted main.tex");
        info.WorkingDirectory = root;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.EnvironmentVariables["TECTONIC_CACHE_DIR"] = Path.Combine(root, "cache");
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
            if (!p.WaitForExit(240000)) {
                try { p.Kill(); } catch (Exception) { }
                log("build " + number + ": stopped after 240 s");
            } else {
                p.WaitForExit();
                log("build " + number + ": exit " + p.ExitCode + ", " + clock.ElapsedMilliseconds + " ms, pdf "
                    + (File.Exists(pdf) ? new FileInfo(pdf).Length + " bytes" : "missing"));
            }
        }
        lock (text) {
            string t = text.ToString();
            log(t.Length > 1200 ? t.Substring(t.Length - 1200) : t);
        }
    }
}
