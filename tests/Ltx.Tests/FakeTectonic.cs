using System.Diagnostics;

namespace Ltx.Tests;

/// <summary>
/// A shell script that stands in for Tectonic (macOS and Linux). It notes every call in a folder
/// of its own and then does what the test says.
/// </summary>
internal sealed class FakeTectonic : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ltx-fake-").FullName;

    public FakeTectonic()
    {
        Program = Path.Combine(_root, "tectonic");
        Succeed();

        // A child process writes the script: a file that this process still holds open cannot be run.
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList =
            {
                "-c",
                "printf '#!/bin/sh\\n. \"%s\"\\n' \"$1\" > \"$2\" && chmod +x \"$2\"",
                "sh",
                Body,
                Program,
            },
        };
        using var shell = Process.Start(start)!;
        shell.WaitForExit();
        Assert.Equal(0, shell.ExitCode);
    }

    public string Program { get; }

    private string Body => Path.Combine(_root, "body.sh");

    private string ReleaseFile => Path.Combine(_root, "release");

    /// <summary>One folder per call: args (one per line), pwd, env, stdin and a copy of the files.</summary>
    public IReadOnlyList<string> Calls => Directory.GetDirectories(_root, "call.*")
        .Where(call => File.Exists(Path.Combine(call, "order"))) // written last, so the notes are complete
        .OrderBy(call => long.Parse(File.ReadAllText(Path.Combine(call, "order")), null))
        .ToList();

    /// <summary>Writes the PDF "%PDF " followed by the main file, and a clean list of the files read.</summary>
    public void Succeed() => Do(Pdf + Deps);

    /// <summary>Like Succeed, but each call first waits until Release is called.</summary>
    public void SucceedWhenReleased() => Do(Wait + Pdf + Deps);

    public void Release() => File.WriteAllText(ReleaseFile, "");

    /// <summary>
    /// Runs these shell lines. $out is the output folder, $deps the makefile rules, $main the main
    /// file, $stem its name without "./" and ".tex", $build the build folder, $call the note folder.
    /// </summary>
    public void Do(string lines)
    {
        var head = $"""
            call=$(mktemp -d "{_root}/call.XXXXXX")
            for one in "$@"; do printf '%s\n' "$one"; done > "$call/args"
            pwd > "$call/pwd"
            env > "$call/env"
            if read -r line; then echo "$line" > "$call/stdin"; fi
            cp -R . "$call/files"
            ls -d "{_root}"/call.* | wc -l | tr -d ' ' > "$call/order.new"
            mv "$call/order.new" "$call/order"
            for last in "$@"; do main=$last; done
            while [ $# -gt 0 ]; do
              case $1 in
                --outdir) out=$2 ;;
                --makefile-rules) deps=$2 ;;
              esac
              shift
            done
            build=$(dirname "$out")
            mkdir -p "$out"
            stem=${"{"}main#./{"}"}
            stem=${"{"}stem%.tex{"}"}

            """;
        File.WriteAllText(Body, (head + lines + "\n").ReplaceLineEndings("\n"));
    }

    public const string Pdf = """
        { printf '%%PDF '; cat "./$main"; } > "$out/$stem.pdf"

        """;

    public const string Deps = """
        printf '%s: %s\n' "$out/$stem.pdf" "$build/src/$stem.tex" > "$deps"

        """;

    private string Wait => $"""
        while [ ! -f "{ReleaseFile}" ]; do sleep 0.05; done

        """;

    public void Dispose()
    {
        Release(); // no script may stay waiting
        Directory.Delete(_root, recursive: true);
    }
}
