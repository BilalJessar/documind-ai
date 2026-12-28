using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DocuMind.Infrastructure.DocumentProcessing;

public interface IPdfPageOcr
{
    string Read(Stream pdf, int page, CancellationToken token);
}

// The ingestion worker owns the PDF stream. Render only the current physical page.
public sealed class TesseractPageOcr : IPdfPageOcr
{
    private readonly string languages;

    public TesseractPageOcr(string languages)
    {
        if (!Regex.IsMatch(languages, @"\A[a-z]{3}(\+[a-z]{3}){0,3}\z"))
            throw new ArgumentException("Use OCR language codes such as eng or eng+urd.", nameof(languages));
        this.languages = languages;
    }

    public string Read(Stream pdf, int page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = Directory.CreateTempSubdirectory("documind-ocr-");
        try
        {
            var path = pdf is FileStream file ? file.Name : CopyInput(pdf, directory.FullName);
            var number = page.ToString(CultureInfo.InvariantCulture);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            Run(directory, timeout.Token, "pdftoppm", "-f", number, "-l", number,
                "-scale-to", "2200", "-gray", "-singlefile", path, "page");
            Run(directory, timeout.Token, "tesseract", "page.pgm", "result", "-l", languages);
            return File.ReadAllText(Path.Combine(directory.FullName, "result.txt")).Trim();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("OCR page time limit exceeded.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string CopyInput(Stream input, string directory)
    {
        var path = Path.Combine(directory, "input.pdf");
        var position = input.Position;
        try
        {
            input.Position = 0;
            using var output = File.Create(path);
            input.CopyTo(output);
        }
        finally { input.Position = position; }
        return path;
    }

    private static void Run(DirectoryInfo directory, CancellationToken token, string tool, params string[] args)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory.FullName,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var path = start.Environment["PATH"];
        start.Environment.Clear();
        start.Environment["PATH"] = path;
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception ex) { throw new OcrException($"Could not start {tool}.", ex); }
        // Discard tool diagnostics because file content can appear in them.
        var drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null));
        try { process.WaitForExitAsync(token).GetAwaiter().GetResult(); }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
            drain.GetAwaiter().GetResult();
        }
        if (process.ExitCode != 0) throw new OcrException($"{tool} could not process the page.");
    }
}

internal sealed class OcrException(string message, Exception? inner = null) : Exception(message, inner);
