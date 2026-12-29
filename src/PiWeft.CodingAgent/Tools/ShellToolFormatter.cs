using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;

namespace PiWeft.CodingAgent.Tools;

/// bash / powershell 共用的结果格式化：截断、完整输出路径、状态行与 structuredContent。
internal sealed record ShellToolOutput(
	string Text,
	JsonObject? Details,
	JsonObject StructuredContent,
	bool IsError);

internal static class ShellToolFormatter
{
	private const long StructuredOutputMaxBytes = 1024 * 1024;

	public static ShellToolOutput Format(
		ShellResult result,
		string tempFilePrefix,
		double wallTimeSeconds,
		string emptyText = "(no output)")
	{
		var truncation = Truncate.Tail(result.Output);
		if (result.OutputTruncated)
		{
			// 内存里只有尾部窗口：行号/字节数按命令的真实总量报告。
			truncation = truncation with { TotalLines = result.TotalLines, TotalBytes = result.TotalBytes };
		}

		var text = truncation.Content.Length > 0 ? truncation.Content : emptyText;
		string? fullOutputPath = result.FullOutputPath;
		var fullOutputError = fullOutputPath is null ? result.FullOutputError : null;
		JsonObject? truncationDetails = null;
		if (truncation.Truncated)
		{
			// 临时目录不可写时 OutputCapture 会退化成只有尾部窗口；这里再写一次也会失败，
			// 不能因此把已经成功的命令变成工具错误。只有 Output 本身是完整内容时才补写；
			// 已被裁剪过的尾部窗口再落一份文件，会把「尾部」伪装成「完整输出」。
			if (fullOutputPath is null)
			{
				if (IsCompleteOutput(result))
				{
					try
					{
						fullOutputPath = ShellRunner.WriteFullOutput(result.Output, tempFilePrefix);
						fullOutputError = null;
					}
					catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
					{
						fullOutputError = exception.Message;
					}
				}
				else if (fullOutputError is null)
				{
					fullOutputError = "only the tail of the output is available";
				}
			}

			truncationDetails = truncation.ToJson();
			var fullHint = fullOutputPath is { Length: > 0 }
				? $" Full output: {fullOutputPath}"
				: fullOutputError is { Length: > 0 }
					? $" Full output could not be saved: {fullOutputError}."
					: " Full output could not be saved.";
			var startLine = truncation.TotalLines - truncation.OutputLines + 1;
			var endLine = truncation.TotalLines;
			if (truncation.LastLinePartial)
			{
				text += $"\n\n[Showing last {Truncate.FormatSize(truncation.OutputBytes)} of line {startLine} (line is {Truncate.FormatSize(LastLineBytes(result.Output))}).{fullHint}]";
			}
			else if (truncation.TruncatedBy == "lines")
			{
				text += $"\n\n[Showing lines {startLine}-{endLine} of {truncation.TotalLines}.{fullHint}]";
			}
			else
			{
				text += $"\n\n[Showing lines {startLine}-{endLine} of {truncation.TotalLines} ({Truncate.FormatSize(Truncate.DefaultMaxBytes)} limit).{fullHint}]";
			}
		}

		var isError = result.ExitCode is { } exitCode && exitCode != 0;
		if (isError)
		{
			text = text.Length > 0
				? $"{text}\n\nCommand exited with code {result.ExitCode}"
				: $"Command exited with code {result.ExitCode}";
		}

		// 与 pi 的 BashToolDetails 一致：details 只带截断信息和完整输出路径。
		// 命令、退出码在工具参数与 structuredContent 里，不重复塞进 details。
		var details = new JsonObject();
		if (truncationDetails is not null)
		{
			details["truncation"] = truncationDetails;
		}

		if (fullOutputPath is { Length: > 0 })
		{
			details["fullOutputPath"] = fullOutputPath;
		}
		else if (fullOutputError is { Length: > 0 })
		{
			details["fullOutputError"] = fullOutputError;
		}

		var structuredOutput = result.Output;
		var structuredTruncated = false;
		if (result.OutputTruncated)
		{
			structuredTruncated = true;
			if (result.FullOutputPath is { Length: > 0 } path)
			{
				try
				{
					var full = ShellRunner.ReadFullOutput(path, StructuredOutputMaxBytes);
					structuredOutput = full.Content;
					structuredTruncated = full.Truncated;
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					// 完整文件不可读时保留尾部窗口；truncated 仍为 true。
				}
			}
		}

		var structured = new JsonObject
		{
			["output"] = structuredOutput,
			["truncated"] = structuredTruncated,
			["exit_code"] = result.ExitCode ?? 0,
			["wall_time_seconds"] = Math.Round(wallTimeSeconds * 10) / 10,
		};
		if (structuredTruncated && fullOutputPath is { Length: > 0 } outputPath)
		{
			structured["full_output_path"] = outputPath;
		}
		else if (structuredTruncated && fullOutputError is { Length: > 0 } error)
		{
			structured["full_output_error"] = error;
		}

		return new ShellToolOutput(text, details.Count > 0 ? details : null, structured, isError);
	}

	public static AgentToolResult UpdateResult(ShellSnapshot snapshot)
	{
		var truncation = Truncate.Tail(snapshot.Content);
		if (snapshot.OutputTruncated)
		{
			truncation = truncation with { TotalLines = snapshot.TotalLines, TotalBytes = snapshot.TotalBytes };
		}

		var details = new JsonObject();
		if (truncation.Truncated)
		{
			details["truncation"] = truncation.ToJson();
			if (snapshot.FullOutputPath is { Length: > 0 } path)
			{
				details["fullOutputPath"] = path;
			}
			else if (snapshot.FullOutputError is { Length: > 0 } error)
			{
				details["fullOutputError"] = error;
			}
		}

		return new AgentToolResult
		{
			Content = [new TextContent { Text = truncation.Content }],
			Details = details.Count > 0 ? details : null,
		};
	}

	public static JsonObject ShellOutputSchema() => new()
	{
		["type"] = "object",
		["properties"] = new JsonObject
		{
			["output"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "Combined stdout and stderr, possibly truncated",
			},
			["truncated"] = new JsonObject { ["type"] = "boolean" },
			["full_output_path"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "Full output, when truncated",
			},
			["full_output_error"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "Why the full output could not be saved, when truncated and saving failed",
			},
			["exit_code"] = new JsonObject { ["type"] = "number" },
			["wall_time_seconds"] = new JsonObject { ["type"] = "number" },
		},
		["required"] = new JsonArray("output", "truncated", "exit_code", "wall_time_seconds"),
	};

	private static bool IsCompleteOutput(ShellResult result) =>
		!result.OutputTruncated || result.TotalBytes <= Truncate.ByteCount(result.Output);

	private static long LastLineBytes(string text)
	{
		// 末行可能是几十 MB 的超长行：按 span 数字节，不切出一份新字符串。
		var span = text.AsSpan();
		var newline = span.LastIndexOf('\n');
		return Truncate.ByteCount(newline < 0 ? span : span[(newline + 1)..]);
	}
}
