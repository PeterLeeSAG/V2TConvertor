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
    public sealed record MergeProgress(
        double Fraction,
        TimeSpan Elapsed,
        TimeSpan? EstimatedTotal,
        TimeSpan? Eta,
        long OutputBytes,
        double BytesPerSecond);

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
        bool overwrite,
        Action<MergeProgress>? progressCallback = null)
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

        double? totalDurationSeconds =
            await TryGetCombinedDurationAsync(fullInputs);
        int targetLossyBitRate = await TryGetMinimumAudioBitRateAsync(fullInputs);

        ProcessStartInfo psi = BuildFfmpegStartInfo(
            fullInputs,
            fullOutput,
            overwrite,
            targetLossyBitRate);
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

        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        var stopwatch = Stopwatch.StartNew();

        progressCallback?.Invoke(new MergeProgress(
            0,
            TimeSpan.Zero,
            null,
            null,
            0,
            0));

        var progressFields = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        DateTime lastProgressReport = DateTime.MinValue;

        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;

            string key = line[..separator];
            string value = line[(separator + 1)..];
            progressFields[key] = value;

            if (!key.Equals("progress", StringComparison.OrdinalIgnoreCase))
                continue;

            bool final = value.Equals("end", StringComparison.OrdinalIgnoreCase);
            if (final ||
                (DateTime.UtcNow - lastProgressReport).TotalMilliseconds >= 250)
            {
                ReportProgress(
                    progressFields,
                    stopwatch,
                    fullOutput,
                    totalDurationSeconds,
                    progressCallback,
                    final);
                lastProgressReport = DateTime.UtcNow;
            }

            progressFields.Clear();
        }

        await process.WaitForExitAsync();
        stopwatch.Stop();

        string stderr = (await stderrTask).Trim();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffmpeg exited with {process.ExitCode}: {stderr}");
        }

        if (!File.Exists(fullOutput))
            throw new IOException($"ffmpeg did not create the output file: '{fullOutput}'");

        long outputBytes = new FileInfo(fullOutput).Length;
        progressCallback?.Invoke(new MergeProgress(
            1,
            stopwatch.Elapsed,
            stopwatch.Elapsed,
            TimeSpan.Zero,
            outputBytes,
            GetBytesPerSecond(outputBytes, stopwatch.Elapsed)));

        return new MergeResult(stopwatch.Elapsed, outputBytes);
    }

    private static async Task<double?> TryGetCombinedDurationAsync(
        IReadOnlyList<string> inputFiles)
    {
        double totalSeconds = 0;
        bool foundDuration = false;

        foreach (string input in inputFiles)
        {
            double? duration = await TryGetDurationAsync(input);
            if (!duration.HasValue)
                continue;

            totalSeconds += duration.Value;
            foundDuration = true;
        }

        return foundDuration ? totalSeconds : null;
    }

    private static async Task<double?> TryGetDurationAsync(string inputPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffprobe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(inputPath);

        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (
            ex is Win32Exception
            or InvalidOperationException)
        {
            return null;
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdoutTask, stderrTask);

        if (process.ExitCode != 0)
            return null;

        string stdout = await stdoutTask;
        string firstLine = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;

        return double.TryParse(
            firstLine,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double duration)
            ? duration
            : null;
    }

    private static async Task<int> TryGetMinimumAudioBitRateAsync(
        IReadOnlyList<string> inputFiles)
    {
        var bitRates = new List<int>(inputFiles.Count);

        foreach (string input in inputFiles)
        {
            int? bitRate = await TryGetAudioBitRateAsync(input);
            if (bitRate is > 0)
                bitRates.Add(bitRate.Value);
        }

        if (bitRates.Count == 0)
            return 128_000;

        int minimumBitRate = bitRates.Min();
        return Math.Clamp(minimumBitRate, 32_000, 320_000);
    }

    private static async Task<int?> TryGetAudioBitRateAsync(string inputPath)
    {
        int? streamBitRate = await TryRunFfprobeBitRateAsync(
            inputPath,
            "-select_streams",
            "a:0",
            "-show_entries",
            "stream=bit_rate");

        if (streamBitRate is > 0)
            return streamBitRate;

        return await TryRunFfprobeBitRateAsync(
            inputPath,
            "-show_entries",
            "format=bit_rate");
    }

    private static async Task<int?> TryRunFfprobeBitRateAsync(
        string inputPath,
        params string[] probeArguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffprobe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        foreach (string argument in probeArguments)
            psi.ArgumentList.Add(argument);
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(inputPath);

        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (
            ex is Win32Exception
            or InvalidOperationException)
        {
            return null;
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdoutTask, stderrTask);

        if (process.ExitCode != 0)
            return null;

        string stdout = await stdoutTask;
        string firstLine = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;

        return int.TryParse(
            firstLine,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int bitRate)
            ? bitRate
            : null;
    }

    private static void ReportProgress(
        IReadOnlyDictionary<string, string> fields,
        Stopwatch stopwatch,
        string outputPath,
        double? totalDurationSeconds,
        Action<MergeProgress>? progressCallback,
        bool final)
    {
        if (progressCallback is null)
            return;

        double fraction = -1;
        if (final)
        {
            fraction = 1;
        }
        else if (totalDurationSeconds.HasValue &&
                 totalDurationSeconds.Value > 0 &&
                 TryParseOutputTime(fields, out double processedSeconds))
        {
            fraction = Math.Clamp(processedSeconds / totalDurationSeconds.Value, 0, 1);
        }

        long outputBytes = 0;
        try
        {
            if (File.Exists(outputPath))
                outputBytes = new FileInfo(outputPath).Length;
        }
        catch (IOException)
        {
            // The file may be briefly locked while ffmpeg opens or updates it.
        }

        TimeSpan elapsed = stopwatch.Elapsed;
        double bytesPerSecond = GetBytesPerSecond(outputBytes, elapsed);
        TimeSpan? eta = null;
        TimeSpan? estimatedTotal = null;

        if (!final && fraction > 0 && fraction < 1)
        {
            estimatedTotal = TimeSpan.FromSeconds(
                elapsed.TotalSeconds / fraction);
            double remainingSeconds =
                Math.Max(0, estimatedTotal.Value.TotalSeconds - elapsed.TotalSeconds);
            eta = TimeSpan.FromSeconds(remainingSeconds);
        }
        else if (final)
        {
            estimatedTotal = elapsed;
            eta = TimeSpan.Zero;
        }

        progressCallback(new MergeProgress(
            fraction,
            elapsed,
            estimatedTotal,
            eta,
            outputBytes,
            bytesPerSecond));
    }

    private static bool TryParseOutputTime(
        IReadOnlyDictionary<string, string> fields,
        out double processedSeconds)
    {
        if (fields.TryGetValue("out_time_us", out string? outTimeUs) &&
            long.TryParse(
                outTimeUs,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long microseconds))
        {
            processedSeconds = microseconds / 1_000_000d;
            return true;
        }

        processedSeconds = 0;
        return false;
    }

    private static double GetBytesPerSecond(long outputBytes, TimeSpan elapsed)
    {
        return elapsed.TotalSeconds > 0
            ? outputBytes / elapsed.TotalSeconds
            : 0;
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
        bool overwrite,
        int targetLossyBitRate)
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
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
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

        AddOutputOptions(psi, outputPath, targetLossyBitRate);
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

    private static void AddOutputOptions(
        ProcessStartInfo psi,
        string outputPath,
        int targetLossyBitRate)
    {
        string extension = Path.GetExtension(outputPath).ToLowerInvariant();
        string targetBitRate =
            $"{Math.Max(32_000, targetLossyBitRate) / 1000}k";

        switch (extension)
        {
            case ".mp3":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libmp3lame");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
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
                psi.ArgumentList.Add(targetBitRate);
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                break;
            case ".aac":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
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
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
                break;
            case ".opus":
            case ".webm":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libopus");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
                break;
            case ".wma":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("wmav2");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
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
                psi.ArgumentList.Add(targetBitRate);
                break;
            case ".eac3":
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("eac3");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add(targetBitRate);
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
