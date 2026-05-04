using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

ParseArgumentsResult parseResult;
try
{
	parseResult = ParseArguments(args);
}
catch (Exception ex)
{
	Console.Error.WriteLine(ex.Message);
	Console.Error.WriteLine();
	PrintUsage();
	return 1;
}

if (parseResult.ShowHelp)
{
	PrintUsage();
	return 0;
}

var ffmpegPath = ResolveFfmpegExecutable(parseResult.FfmpegPath);
if (ffmpegPath is null)
{
	Console.Error.WriteLine("ffmpeg executable not found.");
	Console.Error.WriteLine($"Looked for: {Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")}");
	Console.Error.WriteLine("Also searched directories from PATH for ffmpeg.exe and command resolution via where.exe.");
	Console.Error.WriteLine("Resolve by either placing ffmpeg.exe next to this application, adding ffmpeg command to PATH, or specifying --ffmpeg-path.");
	return 2;
}

var videoPath = Path.GetFullPath(parseResult.VideoPath!);
var instructionPath = Path.GetFullPath(parseResult.InstructionPath!);

if (!File.Exists(videoPath))
{
	Console.Error.WriteLine($"Video file not found: {videoPath}");
	return 1;
}

if (!File.Exists(instructionPath))
{
	Console.Error.WriteLine($"Instruction file not found: {instructionPath}");
	return 1;
}

List<SplitInstruction> instructions;
try
{
	instructions = LoadInstructions(instructionPath);
}
catch (Exception ex)
{
	Console.Error.WriteLine($"Failed to parse instruction file: {ex.Message}");
	return 1;
}

if (instructions.Count == 0)
{
	Console.Error.WriteLine("No valid split instructions were found.");
	return 1;
}

var videoDirectory = Path.GetDirectoryName(videoPath) ?? Environment.CurrentDirectory;
var videoFileNameWithoutExtension = Path.GetFileNameWithoutExtension(videoPath);
var videoExtension = Path.GetExtension(videoPath);
var outputDirectory = Path.Combine(videoDirectory, videoFileNameWithoutExtension);
var encodeProfile = "libx264 preset=slower crf=16, aac 256k";
var maxConcurrency = parseResult.MaxConcurrency ?? GetDefaultMaxConcurrency();

Directory.CreateDirectory(outputDirectory);

Console.WriteLine($"ffmpeg: {ffmpegPath}");
Console.WriteLine($"Encode profile: {encodeProfile}");
Console.WriteLine($"Max concurrency: {maxConcurrency}");

var exitCode = await ProcessInstructionsAsync(
	instructions,
	maxConcurrency,
	videoPath,
	videoFileNameWithoutExtension,
	videoExtension,
	outputDirectory,
	ffmpegPath,
	encodeProfile);

if (exitCode != 0)
{
	return exitCode;
}

Console.WriteLine("Completed.");
return 0;

static async Task<int> ProcessInstructionsAsync(
	List<SplitInstruction> instructions,
	int maxConcurrency,
	string videoPath,
	string videoFileNameWithoutExtension,
	string videoExtension,
	string outputDirectory,
	string ffmpegPath,
	string encodeProfile)
{
	using var cts = new CancellationTokenSource();
	using var semaphore = new SemaphoreSlim(maxConcurrency);
	var firstFailure = default(SegmentFailure?);
	var failureLock = new object();

	Console.CancelKeyPress += OnCancelKeyPress;

	try
	{
		var tasks = instructions.Select(async instruction =>
		{
			try
			{
				await semaphore.WaitAsync(cts.Token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				if (cts.IsCancellationRequested)
				{
					return;
				}

				var outputFileName = $"{videoFileNameWithoutExtension}sh{instruction.NumberText}{videoExtension}";
				var outputPath = Path.Combine(outputDirectory, outputFileName);
				var segmentDuration = instruction.End - instruction.Start;
				var stopwatch = Stopwatch.StartNew();
				LogInfo($"[Segment #{instruction.Number}] Start {ToHhMmSs(instruction.Start)} - {ToHhMmSs(instruction.End)} ({FormatDuration(segmentDuration)}) => {outputPath}");

				var ffmpegArgs = BuildFfmpegArgs(videoPath, instruction.Start, instruction.End, encodeProfile, outputPath);
				var result = await RunFfmpegAsync(ffmpegPath, ffmpegArgs, cts.Token, instruction.Number, segmentDuration);
				stopwatch.Stop();

				if (result.ExitCode != 0)
				{
					LogError($"[Segment #{instruction.Number}] Failed (exit={result.ExitCode}) after {FormatDuration(stopwatch.Elapsed)}");
					lock (failureLock)
					{
						firstFailure ??= new SegmentFailure(instruction.Number, ffmpegArgs, result.ExitCode, result.StdOut, result.StdErr);
					}

					cts.Cancel();
					return;
				}

				LogInfo($"[Segment #{instruction.Number}] End ({FormatDuration(stopwatch.Elapsed)}) => {outputPath}");
			}
			finally
			{
				semaphore.Release();
			}
		});

		await Task.WhenAll(tasks);
	}
	finally
	{
		Console.CancelKeyPress -= OnCancelKeyPress;
	}

	if (firstFailure is not null)
	{
		Console.Error.WriteLine($"ffmpeg failed for instruction #{firstFailure.Number}.");
		Console.Error.WriteLine($"ffmpeg args: {firstFailure.Args}");
		if (!string.IsNullOrWhiteSpace(firstFailure.StdOut))
		{
			Console.Error.WriteLine(firstFailure.StdOut);
		}

		if (!string.IsNullOrWhiteSpace(firstFailure.StdErr))
		{
			Console.Error.WriteLine(firstFailure.StdErr);
		}

		return firstFailure.ExitCode;
	}

	if (cts.IsCancellationRequested)
	{
		Console.Error.WriteLine("Canceled.");
		return 130;
	}

	return 0;

	void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
	{
		e.Cancel = true;
		cts.Cancel();
	}
}

static async Task<FfmpegRunResult> RunFfmpegAsync(
	string ffmpegPath,
	string ffmpegArgs,
	CancellationToken cancellationToken,
	int segmentNumber,
	TimeSpan segmentDuration)
{
	var startInfo = new ProcessStartInfo
	{
		FileName = ffmpegPath,
		Arguments = ffmpegArgs,
		RedirectStandardError = true,
		RedirectStandardOutput = true,
		UseShellExecute = false,
		CreateNoWindow = true,
	};

	Process? process;
	try
	{
		process = Process.Start(startInfo);
	}
	catch (Exception ex)
	{
		return new FfmpegRunResult(2, string.Empty, $"Failed to start ffmpeg process: {ex.Message}{Environment.NewLine}ffmpeg command/path: {ffmpegPath}");
	}

	if (process is null)
	{
		return new FfmpegRunResult(1, string.Empty, "Failed to start ffmpeg process.");
	}

	using (process)
	{
		using var cancellationRegistration = cancellationToken.Register(() =>
		{
			try
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
			}
			catch
			{
				// Best effort cancellation.
			}
		});

		var stdOutBuilder = new StringBuilder();
		var stdErrBuilder = new StringBuilder();
		var latestOutTime = TimeSpan.Zero;

		var stdOutTask = Task.Run(async () =>
		{
			while (true)
			{
				var line = await process.StandardOutput.ReadLineAsync();
				if (line is null)
				{
					break;
				}

				stdOutBuilder.AppendLine(line);

				if (TryParseProgressOutTime(line, out var outTime))
				{
					latestOutTime = outTime;
					LogProgressEvent(segmentNumber, latestOutTime, segmentDuration, "out_time");
					continue;
				}

				if (line.StartsWith("progress=", StringComparison.Ordinal))
				{
					var progressState = line["progress=".Length..];
					LogProgressEvent(segmentNumber, latestOutTime, segmentDuration, progressState);
				}
			}
		});

		var stdErrTask = Task.Run(async () =>
		{
			while (true)
			{
				var line = await process.StandardError.ReadLineAsync();
				if (line is null)
				{
					break;
				}

				stdErrBuilder.AppendLine(line);
			}
		});

		await process.WaitForExitAsync(CancellationToken.None);
		await Task.WhenAll(stdOutTask, stdErrTask);

		return new FfmpegRunResult(process.ExitCode, stdOutBuilder.ToString(), stdErrBuilder.ToString());
	}
}

static string BuildFfmpegArgs(string videoPath, TimeSpan start, TimeSpan end, string encodeProfile, string outputPath)
{
	_ = encodeProfile;
	return
		$"-y -v error -nostats -progress pipe:1 -i \"{videoPath}\" -ss {ToFfmpegTime(start)} -to {ToFfmpegTime(end)} " +
		$"-c:v libx264 -preset slower -crf 16 -pix_fmt yuv420p -c:a aac -b:a 256k -movflags +faststart \"{outputPath}\"";
}

static bool TryParseProgressOutTime(string line, out TimeSpan outTime)
{
	outTime = TimeSpan.Zero;

	if (line.StartsWith("out_time=", StringComparison.Ordinal))
	{
		var value = line["out_time=".Length..];
		if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed))
		{
			outTime = parsed;
			return true;
		}
	}

	if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
	{
		var value = line["out_time_us=".Length..];
		if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
		{
			outTime = TimeSpan.FromTicks(microseconds * 10);
			return true;
		}
	}

	if (line.StartsWith("out_time_ms=", StringComparison.Ordinal))
	{
		var value = line["out_time_ms=".Length..];
		if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawValue))
		{
			outTime = rawValue > 1_000_000
				? TimeSpan.FromTicks(rawValue * 10)
				: TimeSpan.FromMilliseconds(rawValue);
			return true;
		}
	}

	return false;
}

static void LogProgressEvent(int segmentNumber, TimeSpan outTime, TimeSpan segmentDuration, string stage)
{
	var percent = segmentDuration <= TimeSpan.Zero
		? 0d
		: Math.Clamp(outTime.TotalMilliseconds / segmentDuration.TotalMilliseconds * 100d, 0d, 100d);

	LogInfo($"[Segment #{segmentNumber}] Progress {percent,6:F2}% ({FormatDuration(outTime)}/{FormatDuration(segmentDuration)}) state={stage}");
}

static string FormatDuration(TimeSpan value)
{
	return $"{(int)value.TotalHours:D2}:{value.Minutes:D2}:{value.Seconds:D2}.{value.Milliseconds:D3}";
}

static void LogInfo(string message)
{
	Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}

static void LogError(string message)
{
	Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}

static int GetDefaultMaxConcurrency()
{
	return Math.Max(2, Math.Min(Environment.ProcessorCount / 2, 8));
}

static int ParseMaxConcurrency(string value)
{
	if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
	{
		throw new InvalidOperationException("--max-concurrency must be an integer greater than or equal to 1.");
	}

	return parsed;
}

static ParseArgumentsResult ParseArguments(string[] args)
{
	if (args.Length == 0)
	{
		return new ParseArgumentsResult(true, null, null, null);
	}

	string? ffmpegPath = null;
	int? maxConcurrency = null;
	var positional = new List<string>();

	for (var index = 0; index < args.Length; index++)
	{
		var arg = args[index];

		if (string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase) ||
			string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase))
		{
			return new ParseArgumentsResult(true, null, null, ffmpegPath);
		}

		if (string.Equals(arg, "-f", StringComparison.OrdinalIgnoreCase) ||
			string.Equals(arg, "--ffmpeg-path", StringComparison.OrdinalIgnoreCase))
		{
			if (index + 1 >= args.Length)
			{
				throw new InvalidOperationException("Missing value for --ffmpeg-path.");
			}

			ffmpegPath = args[++index];
			continue;
		}

		if (string.Equals(arg, "--max-concurrency", StringComparison.OrdinalIgnoreCase))
		{
			if (index + 1 >= args.Length)
			{
				throw new InvalidOperationException("Missing value for --max-concurrency.");
			}

			maxConcurrency = ParseMaxConcurrency(args[++index]);
			continue;
		}

		if (arg.StartsWith('-', StringComparison.Ordinal) && positional.Count == 0)
		{
			throw new InvalidOperationException($"Unknown option: {arg}");
		}

		positional.Add(arg);
	}

	if (positional.Count != 2)
	{
		throw new InvalidOperationException("Expected <video-file-path> and <split-instruction-file-path>.");
	}

	return new ParseArgumentsResult(false, positional[0], positional[1], ffmpegPath, maxConcurrency);
}

static void PrintUsage()
{
	Console.WriteLine("Usage: DougaDivider [options] <video-file-path> <split-instruction-file-path>");
	Console.WriteLine();
	Console.WriteLine("Options:");
	Console.WriteLine("  -f, --ffmpeg-path <PATH>  Path to ffmpeg.exe (default: app directory, then PATH)");
	Console.WriteLine("  --max-concurrency <N>     Number of segments to process in parallel (default: auto)");
	Console.WriteLine("  -h, --help                Show this help");
}

static string? ResolveFfmpegExecutable(string? explicitPath)
{
	if (!string.IsNullOrWhiteSpace(explicitPath))
	{
		var fullPath = Path.GetFullPath(explicitPath);
		if (!File.Exists(fullPath))
		{
			throw new InvalidOperationException($"ffmpeg not found at specified path: {fullPath}");
		}

		return fullPath;
	}

	var siblingPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
	if (File.Exists(siblingPath))
	{
		return siblingPath;
	}

	var pathResolved = TryFindInPath("ffmpeg.exe");
	if (pathResolved is not null)
	{
		return pathResolved;
	}

	var whereResolved = TryResolveByWhere("ffmpeg");
	if (whereResolved is not null)
	{
		return whereResolved;
	}

	return "ffmpeg";
}

static string? TryFindInPath(string executableName)
{
	var pathValue = Environment.GetEnvironmentVariable("PATH");
	if (string.IsNullOrWhiteSpace(pathValue))
	{
		return null;
	}

	foreach (var entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
	{
		var candidate = Path.Combine(entry, executableName);
		if (File.Exists(candidate))
		{
			return candidate;
		}
	}

	return null;
}

static string? TryResolveByWhere(string commandName)
{
	try
	{
		var startInfo = new ProcessStartInfo
		{
			FileName = "where.exe",
			Arguments = commandName,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		using var process = Process.Start(startInfo);
		if (process is null)
		{
			return null;
		}

		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();

		if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
		{
			return null;
		}

		foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			if (File.Exists(line))
			{
				return line;
			}
		}
	}
	catch
	{
		return null;
	}

	return null;
}

static List<SplitInstruction> LoadInstructions(string instructionPath)
{
	var lines = File.ReadAllLines(instructionPath);
	var rowPattern = new Regex(
		"^\\|\\s*(?<num>\\d+)\\s*\\|\\s*(?<start>\\d{2}:\\d{2}:\\d{2})\\s*-\\s*(?<end>\\d{2}:\\d{2}:\\d{2})\\s*\\|",
		RegexOptions.Compiled);

	var results = new List<SplitInstruction>();
	TimeSpan? previousEnd = null;

	foreach (var line in lines)
	{
		var match = rowPattern.Match(line);
		if (!match.Success)
		{
			continue;
		}

		var number = int.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
		var start = ParseHhMmSs(match.Groups["start"].Value);
		var end = ParseHhMmSs(match.Groups["end"].Value);

		if (end <= start)
		{
			throw new InvalidOperationException(
				$"Invalid range at #{number}: end must be greater than start.");
		}

		if (previousEnd.HasValue && start != previousEnd.Value)
		{
			throw new InvalidOperationException(
				$"Invalid continuity at #{number}: expected start {ToHhMmSs(previousEnd.Value)} but was {ToHhMmSs(start)}.");
		}

		var numberText = match.Groups["num"].Value;
		results.Add(new SplitInstruction(number, numberText, start, end));
		previousEnd = end;
	}

	return results;
}

static TimeSpan ParseHhMmSs(string value)
{
	if (!TimeSpan.TryParseExact(value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var parsed))
	{
		throw new InvalidOperationException($"Invalid time format: {value}. Expected hh:mm:ss.");
	}

	return parsed;
}

static string ToFfmpegTime(TimeSpan time) => ToHhMmSs(time);

static string ToHhMmSs(TimeSpan time)
{
	var hours = (int)time.TotalHours;
	return $"{hours:D2}:{time.Minutes:D2}:{time.Seconds:D2}";
}

internal sealed record ParseArgumentsResult(bool ShowHelp, string? VideoPath, string? InstructionPath, string? FfmpegPath, int? MaxConcurrency = null);
internal sealed record SegmentFailure(int Number, string Args, int ExitCode, string StdOut, string StdErr);
internal sealed record FfmpegRunResult(int ExitCode, string StdOut, string StdErr);
internal sealed record SplitInstruction(int Number, string NumberText, TimeSpan Start, TimeSpan End);
