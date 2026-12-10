using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;

namespace Qwen3AsrOllama;

public static class AudioMerger
{
    private static readonly string[] InputExtensions =
    {
        ".m4a", ".mp3", ".wav", ".mp4", ".ogg", ".flac", ".aac",
        ".wma", ".opus", ".aiff", ".aif", ".ac3", ".eac3", ".mka", ".webm"
    };

    private static readonly string[] OutputExtensions =
    {
        ".m4a", ".mp3", ".wav", ".mp4", ".ogg", ".flac", ".aac",
        ".opus", ".wma", ".aiff", ".aif", ".ac3", ".eac3", ".mka", ".webm"
    };

    public sealed record MergeResult(TimeSpan Elapsed, long OutputBytes);

    public static IEnumerable<string> DiscoverFiles(
        IReadOnlyList<string> inputs,
        bool recursive,
        string? excludedOutputPath = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        string? excludedFullPath = null;
        if (!string.IsNullOrWhiteSpace(excludedOutputPath))
            excludedFullPath = Path.GetFullPath(excludedOutputPath);

        var discovered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input))
                throw new ArgumentException("Input paths cannot be empty.", nameof(inputs));

            if (File.Exists(input))
            {
                AddFile(input, seen, discovered, excludedFullPath);
                continue;
            }

            if (Directory.Exists(input))
            {
                var searchOption = recursive
                    ? SearchOption.AllDirectories
                    : SearchOption.TopDirectoryOnly;

                foreach (string file in Directory
                    .EnumerateFiles(input, "*", searchOption)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    if (IsInputExtension(file))
                        AddFile(file, seen, discovered, excludedFullPath);
                }

                continue;
            }

            throw new FileNotFoundException(
                $"Input file or directory was not found: '{input}'",
                input);
        }

        if (discovered.Count == 0)
            throw new InvalidOperationException(
                "No supported audio files were found in the merge inputs.");

        return discovered;
    }

    public static async Task<MergeResult> MergeAsync(
        IReadOnlyList<string> inputFiles,
        string outputPath,
        bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(inputFiles);
        if (inputFiles.Count == 0)
            throw new ArgumentException("At least one input file is required.", nameof(inputFiles));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("An output path is required.", nameof(outputPath));

        var fullInputs = new List<string>(inputFiles.Count);
        foreach (string input in inputFiles)
        {
            if (!File.Exists(input))
                throw new FileNotFoundException("Input audio file was not found.", input);

            if (!IsInputExtension(input))
            {
                throw new NotSupportedException(
                    $"Unsupported input extension: {Path.GetExtension(input)}");
            }

            fullInputs.Add(Path.GetFullPath(input));
        }

        string fullOutput = Path.GetFullPath(outputPath);
        string outputExtension = Path.GetExtension(fullOutput).ToLowerInvariant();
        if (!OutputExtensions.Contains(outputExtension))
        {
            throw new NotSupportedException(
                $"Unsupported output extension: {Path.GetExtension(fullOutput)}");
        }

        if (fullInputs.Any(input =>
            string.Equals(input, fullOutput, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "The output file cannot be one of the input files.");
        }

        if (File.Exists(fullOutput) && !overwrite)
        {
            throw new IOException(
                $"Output already exists: '{fullOutput}'. Use --overwrite to replace it.");
        }

        string? outputDirectory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
            Directory.CreateDirectory(outputDirectory);

        ProcessStartInfo psi = BuildFfmpegStartInfo(fullInputs, fullOutput, overwrite);
        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "ffmpeg is not available. Install ffmpeg and add it to PATH.", ex);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        var stopwatch = Stopwatch.StartNew();

        await process.WaitForExitAsync();
        await Task.WhenAll(stdoutTask, stderrTask);
        stopwatch.Stop();

        string stderr = (await stderrTask).Trim();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffmpeg exited with {process.ExitCode}: {stderr}");
        }

        if (!File.Exists(fullOutput))
            throw new IOException($"ffmpeg did not create the output file: '{fullOutput}'");

        return new MergeResult(
            stopwatch.Elapsed,
            new FileInfo(fullOutput).Length);
    }

    private static void AddFile(
        string path,
        ISet<string> seen,
        ICollection<string> discovered,
        string? excludedFullPath)
    {
        string fullPath = Path.GetFullPath(path);
        if (!string.Equals(fullPath, excludedFullPath, StringComparison.OrdinalIgnoreCase) &&
            seen.Add(fullPath))
        {
            discovered.Add(fullPath);
        }
    }

    private static bool IsInputExtension(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return InputExtensions.Contains(extension);
    }

    private static ProcessStartInfo BuildFfmpegStartInfo(
        IReadOnlyList<string> inputFiles,
        string outputPath,
        bool overwrite)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add(overwrite ? "-y" : "-n");

        foreach (string input in inputFiles)
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(input);
        }

        psi.ArgumentList.Add("-filter_complex");
        psi.ArgumentList.Add(BuildConcatFilter(inputFiles.Count));
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("[outa]");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("48000");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");

        AddOutputOptions(psi, outputPath);
        psi.ArgumentList.Add(outputPath);
        return psi;
    }

    private static string BuildConcatFilter(int inputCount)
    {
        var filters = new List<string>(inputCount + 1);
        var concatInputs = new List<string>(inputCount);

        for (int i = 0; i < inputCount; i++)
        {
            string label = $"a{i}";
            filters.Add(
                $"[{i}:a:0]aresample=48000:async=1:first_pts=0," +
                $"aformat=sample_fmts=fltp:channel_layouts=stereo[{label}]");
            concatInputs.Add($"[{label}]");
        }

        if (inputCount == 1)
            filters[0] = filters[0].Replace("[a0]", "[outa]");
        else
            filters.Add($"{string.Join(string.Empty, concatInputs)}concat=n={inputCount}:v=0:a=1[outa]");

        return string.Join(";", filters);
    }

    private static void AddOutputOptions(ProcessStartInfo psi, string outputPath)
    {
        string extension = Path.GetExtension(outputPath).ToLowerInvariant();

        switch (extension)
        {
            case ".mp3":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libmp3lame");
                psi.ArgumentList.Add("-q:a");
                psi.ArgumentList.Add("2");
                break;
            case ".wav":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("pcm_s16le");
                break;
            case ".m4a":
            case ".mp4":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                break;
            case ".aac":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("adts");
                break;
            case ".flac":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("flac");
                break;
            case ".ogg":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libvorbis");
                psi.ArgumentList.Add("-q:a");
                psi.ArgumentList.Add("5");
                break;
            case ".opus":
            case ".webm":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libopus");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
                break;
            case ".wma":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("wmav2");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                break;
            case ".aiff":
            case ".aif":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("pcm_s16be");
                break;
            case ".ac3":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("ac3");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                break;
            case ".eac3":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("eac3");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                break;
            case ".mka":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("flac");
                break;
            default:
                throw new NotSupportedException(
                    $"Unsupported output extension: {extension}");
        }
    }
}
