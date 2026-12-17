using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

// Terminal counterpart to GpuLauncher: "nvrun code ." starts a program on the NVIDIA GPU.
// Resolves the program via PATH, keeps the current directory and reports errors on stderr.
// Like GpuLauncher, it only changes the environment of the started process.
internal static class NvRun
{
    private const string ShimNvidia = "0x800000001";
    private const int ExitUsage = 2;
    private const int ExitCannotStart = 126;
    private const int ExitNotFound = 127;

    private static readonly string[] Extensions = { ".com", ".exe", ".bat", ".cmd" };

    private static bool HasExecutableExtension(string path)
    {
        return Array.IndexOf(Extensions, Path.GetExtension(path).ToLowerInvariant()) >= 0;
    }

    private static bool IsBatch(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".bat" || ext == ".cmd";
    }

    private static string FindWithExtensions(string basePath)
    {
        if (HasExecutableExtension(basePath) && File.Exists(basePath))
            return Path.GetFullPath(basePath);

        // Files without an executable extension are skipped on purpose: VS Code's bin folder,
        // for example, holds a "code" shell script next to "code.cmd".
        foreach (string ext in Extensions)
        {
            if (File.Exists(basePath + ext))
                return Path.GetFullPath(basePath + ext);
        }
        return null;
    }

    private static string ResolveProgram(string name)
    {
        if (name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
            return FindWithExtensions(name);

        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string entry in path.Split(';'))
        {
            string dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                string found = FindWithExtensions(Path.Combine(dir, name));
                if (found != null) return found;
            }
            catch (ArgumentException) { } // malformed PATH entry
            catch (NotSupportedException) { }
        }
        return null;
    }

    // Everything after the program name, exactly as typed, so no re-quoting is needed.
    private static string GetRawArguments()
    {
        string line = Environment.CommandLine;
        int pos = SkipToken(line, 0);  // nvrun itself
        pos = SkipToken(line, pos);    // program name
        return line.Substring(pos);
    }

    private static int SkipToken(string line, int pos)
    {
        bool quoted = false;
        while (pos < line.Length && (quoted || !char.IsWhiteSpace(line[pos])))
        {
            if (line[pos] == '"') quoted = !quoted;
            pos++;
        }
        while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
        return pos;
    }

    // Quotes for cmd.exe, which would otherwise interpret characters such as & | > and %.
    private static string QuoteForBatch(string arg)
    {
        if (arg.IndexOfAny(new[] { '\r', '\n' }) >= 0)
            throw new ArgumentException("Line breaks cannot be passed to batch files.");

        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                sb.Append(c);
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes);
                sb.Append("\"\"");
            }
            else if (c == '%')
            {
                // Expands to a literal % and stops cmd.exe from seeing a %VARIABLE%.
                sb.Append("%%cd:~,%");
            }
            else
            {
                sb.Append(c);
            }
            backslashes = 0;
        }
        sb.Append('\\', backslashes);
        return sb.Append('"').ToString();
    }

    private static ProcessStartInfo CreateStartInfo(string program, string[] args)
    {
        var psi = new ProcessStartInfo { UseShellExecute = false };
        if (IsBatch(program))
        {
            var line = new StringBuilder(QuoteForBatch(program));
            for (int i = 1; i < args.Length; i++)
                line.Append(' ').Append(QuoteForBatch(args[i]));

            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = "/e:ON /v:OFF /d /s /c \"" + line + "\"";
        }
        else
        {
            psi.FileName = program;
            psi.Arguments = GetRawArguments();
        }
        psi.EnvironmentVariables["SHIM_MCCOMPAT"] = ShimNvidia;
        psi.EnvironmentVariables["SHIM_RENDERING_MODE"] = ShimNvidia;
        return psi;
    }

    // Reads the PE header. Windowed programs should not block the terminal.
    private static bool IsWindowedProgram(string path)
    {
        const ushort SubsystemWindowsGui = 2;
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt16() != 0x5A4D) return false; // "MZ"
                stream.Position = 0x3C;
                uint peOffset = reader.ReadUInt32();
                stream.Position = peOffset;
                if (reader.ReadUInt32() != 0x00004550) return false; // "PE\0\0"
                stream.Position = peOffset + 24 + 68; // optional header, Subsystem
                return reader.ReadUInt16() == SubsystemWindowsGui;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "-h" || args[0] == "--help" || args[0] == "/?")
        {
            (args.Length == 0 ? Console.Error : Console.Out).WriteLine(
                "Runs a program on the NVIDIA GPU, for this launch only.\n\n" +
                "Usage:   nvrun <program> [arguments...]\n" +
                "Example: nvrun code .");
            return args.Length == 0 ? ExitUsage : 0;
        }

        try
        {
            string program = ResolveProgram(args[0]);
            if (program == null)
            {
                Console.Error.WriteLine("nvrun: program not found: " + args[0]);
                return ExitNotFound;
            }

            // Ctrl+C also reaches the child, which decides what to do; keep waiting for it.
            Console.CancelKeyPress += (sender, e) => e.Cancel = true;

            using (Process process = Process.Start(CreateStartInfo(program, args)))
            {
                if (!IsBatch(program) && IsWindowedProgram(program)) return 0;
                process.WaitForExit();
                return process.ExitCode;
            }
        }
        catch (Exception ex)
        {
            if (!(ex is Win32Exception || ex is ArgumentException || ex is NotSupportedException || ex is IOException))
                throw;
            Console.Error.WriteLine("nvrun: cannot start " + args[0] + ": " + ex.Message);
            return ExitCannotStart;
        }
    }
}
