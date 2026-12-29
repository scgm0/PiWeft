using System.Net;
using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Subagents;

using PiWeft.Ai.Json;
namespace PiWeft.Cli;

/// 为 <c>export_html</c> 把会话渲染成自包含的 HTML：先是会话元数据，
/// 然后是当前分支的每条消息。不含脚本与外部资源，因此文件在任何地方都能打开。
public static class SessionHtml
{
	public static string Render(CodingAgentSession session, bool safe = false)
	{
		var scope = safe ? RedactionScope.From(session.Cwd) : null;
		var title = scope is null ? SessionTitle(session) : SessionRedaction.Text(SessionTitle(session), scope);
		var builder = new StringBuilder();
		builder.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n");
		builder.Append("<title>").Append(Escape(title)).Append("</title>\n");
		builder.Append("<style>\n").Append(Styles).Append("</style>\n</head>\n<body>\n");

		builder.Append("<header>\n<h1>").Append(Escape(title)).Append("</h1>\n<dl>\n");
		Row(builder, "Session", session.Session.SessionId);
		Row(builder, "File", safe ? SessionRedaction.HiddenSessionFile : session.Session.SessionFile ?? "(not persisted)");
		Row(builder, "Working directory", safe ? SessionRedaction.HiddenWorkspace : session.Cwd);
		Row(builder, "Model", $"{session.Model.Provider}/{session.Model.Id}");
		Row(builder, "Thinking level", session.ThinkingLevel);
		builder.Append("</dl>\n</header>\n<main>\n");

		// pi 1.5 的导出包含运行时系统提示词与工具声明；它们不写会话文件，只能从活会话取。
		// 安全导出跳过：系统提示词里带工作目录、项目规则与用户配置。
		if (!safe)
		{
			builder.Append("<details class=\"system-prompt\"><summary>system prompt</summary><pre>")
				.Append(Escape(session.CurrentSystemPrompt))
				.Append("</pre></details>\n");
			if (session.DeclaredTools.Count > 0)
			{
				builder.Append("<details class=\"tools\"><summary>tools</summary><ul>\n");
				foreach (var tool in session.DeclaredTools)
				{
					builder.Append("<li><code>").Append(Escape(tool.Name)).Append("</code> ")
						.Append(Escape(tool.Description)).Append("</li>\n");
				}

				builder.Append("</ul></details>\n");
			}
		}

		foreach (var message in session.Session.BuildProjectedMessages())
		{
			RenderMessage(builder, scope is null ? message : SessionRedaction.Message(message, scope));
		}

		builder.Append("</main>\n</body>\n</html>\n");
		return builder.ToString();
	}

	private static string ReportLabel(string? customType) => customType switch
	{
		SubagentHub.ResultMessageType => "subagent result",
		SubagentHub.MessageType => "parent session message",
		SubagentHub.NoteMessageType => "subagent note",
		PiWeftProtocol.LinkedReportMessageType => "linked session report",
		PiWeftProtocol.LinkedMessageType => "linked session message",
		_ => "report",
	};

	private static string SessionTitle(CodingAgentSession session)
	{
		if (session.SessionName is { Length: > 0 } name)
		{
			return name;
		}

		var first = session.Session.FirstUserMessageText();
		return first is { Length: > 0 } ? first : $"Session {session.Session.SessionId}";
	}

	/// 单条消息的渲染结果（导出回归测试用，不写文件）。
	internal static string RenderMessageForTests(Message message)
	{
		var builder = new StringBuilder();
		RenderMessage(builder, message);
		return builder.ToString();
	}

	private static void RenderMessage(StringBuilder builder, Message message)
	{
		switch (message)
		{
			case UserMessage { Content.Text: { Length: 0 } }:
				// 继续生成的空标记只是准入记录，没有正文，不进导出的阅读视图。
				break;

			// 注入的回报是 user 角色，但用户没写它：导出里也单列一类，别冒充用户发言。
			case UserMessage user when !user.IsUserAuthored:
				if (!user.Display) break;
				builder.Append("<article class=\"report\">\n<h2>")
					.Append(Escape(ReportLabel(user.CustomType)))
					.Append("</h2>\n");
				RenderContent(builder, user.Content);
				builder.Append("</article>\n");
				break;

			case UserMessage user:
				builder.Append("<article class=\"user\">\n<h2>user</h2>\n");
				RenderContent(builder, user.Content);
				builder.Append("</article>\n");
				break;

			case AssistantMessage assistant:
				builder.Append("<article class=\"assistant\">\n<h2>assistant</h2>\n");
				// 旧会话里落过 DSML/XML 工具标记残片；导出视图与界面保持一致，不把残片铺出来。
				var stripDsml = DsmlMarkup.IsTarget(assistant.Model, assistant.Provider);
				foreach (var block in assistant.Content)
				{
					switch (block)
					{
						case TextContent text:
							MarkdownBody(builder, stripDsml ? DsmlMarkup.Strip(text.Text) : text.Text);
							break;

						case ThinkingContent thinking:
						{
							var visibleThinking = stripDsml ? DsmlMarkup.Strip(thinking.Thinking) : thinking.Thinking;
							if (string.IsNullOrWhiteSpace(visibleThinking))
							{
								break;
							}

							builder.Append("<details><summary>thinking</summary><pre>")
								.Append(Escape(visibleThinking))
								.Append("</pre></details>\n");
							break;
						}

						case ToolCall call:
							builder.Append("<pre class=\"tool\">→ ").Append(Escape(call.Name)).Append(' ')
								.Append(Escape(call.Arguments.ToJsonString(PiJson.NodeOptions))).Append("</pre>\n");
							break;

						case ImageContent:
							builder.Append("<p class=\"image\">[image]</p>\n");
							break;
					}
				}

				if (assistant.ErrorMessage is { Length: > 0 } error)
				{
					builder.Append("<pre class=\"error\">").Append(Escape(error)).Append("</pre>\n");
				}

				builder.Append("</article>\n");
				break;

			case ToolResultMessage result:
				builder.Append("<article class=\"tool-result\">\n<h2>tool</h2>\n");
				builder.Append("<p class=\"tool\">").Append(Escape(result.ToolName)).Append("</p>\n");
				// 工具输出常带终端颜色与 OSC 8 超链接：转成内联样式与 <a>，
				// 否则导出文件里露出的是 `[38;2;…m` 这样的转义码。
				RenderBlocks(builder, result.Content, ansi: true);
				builder.Append("</article>\n");
				break;

			case SystemMessage system:
			{
				// 只带撤回的中段条目正文为空，带上说明才看得出那一节是在这里撤掉的。
				var text = Transcript.RenderSystemMessageUpdate(system);
				if (text.Length == 0)
				{
					break;
				}

				builder.Append("<details class=\"system\"><summary>system</summary><pre>")
					.Append(Escape(text))
					.Append("</pre></details>\n");
				break;
			}

			case CustomMessage custom:
				// 压缩与分支摘要以自己的角色作为自定义消息出现。
				var role = custom.CustomRole is "compaction" or "branchSummary" ? "summary" : "custom";
				builder.Append("<article class=\"").Append(role).Append("\">\n<h2>")
					.Append(Escape(custom.CustomRole))
					.Append("</h2>\n");
				RenderContent(builder, custom.Content);
				builder.Append("</article>\n");
				break;
		}
	}

	private static void RenderContent(StringBuilder builder, MessageContent content, bool ansi = false)
	{
		if (content.Blocks is { Count: > 0 } blocks)
		{
			RenderBlocks(builder, blocks, ansi, markdown: !ansi);
			return;
		}

		if (ansi)
		{
			builder.Append("<pre>").Append(RenderText(content.Text ?? string.Empty, ansi: true)).Append("</pre>\n");
			return;
		}

		MarkdownBody(builder, content.Text ?? string.Empty);
	}

	private static void RenderBlocks(StringBuilder builder, IReadOnlyList<ContentBlock> blocks, bool ansi = false, bool markdown = false)
	{
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent text:
					if (markdown)
					{
						MarkdownBody(builder, text.Text);
					}
					else
					{
						builder.Append("<pre>").Append(RenderText(text.Text, ansi)).Append("</pre>\n");
					}

					break;

				case ImageContent image:
					builder.Append("<img alt=\"image\" src=\"data:")
						.Append(Escape(image.MimeType))
						.Append(";base64,")
						.Append(Escape(image.Data))
						.Append("\">\n");
					break;
			}
		}
	}

	private static void MarkdownBody(StringBuilder builder, string text)
	{
		var html = MarkdownHtml.Render(AnsiHtml.StripEscapes(text));
		if (html.Length == 0)
		{
			return;
		}

		builder.Append("<div class=\"markdown-body\">").Append(html).Append("</div>\n");
	}

	private static void Row(StringBuilder builder, string label, string value) =>
		builder.Append("<dt>").Append(Escape(label)).Append("</dt><dd>").Append(Escape(value)).Append("</dd>\n");

	private static string Escape(string value) => WebUtility.HtmlEncode(value);

	/// 工具输出走 ANSI 转换；其余正文只剥转义码，不解释颜色。
	private static string RenderText(string value, bool ansi) =>
		ansi ? AnsiHtml.ToHtml(value) : Escape(AnsiHtml.StripEscapes(value));

	private const string Styles = """
		:root { color-scheme: light dark; }
		body { font-family: system-ui, sans-serif; margin: 0 auto; max-width: 60rem; padding: 1.5rem; line-height: 1.5; }
		header h1 { font-size: 1.3rem; margin-bottom: .5rem; }
		dl { display: grid; grid-template-columns: max-content 1fr; gap: .25rem 1rem; font-size: .85rem; opacity: .8; }
		dt { font-weight: 600; }
		dd { margin: 0; overflow-wrap: anywhere; }
		article { border-left: 3px solid #8884; padding: .5rem 0 .5rem 1rem; margin: 1rem 0; }
		article h2 { font-size: .75rem; text-transform: uppercase; letter-spacing: .05em; opacity: .6; margin: 0 0 .35rem; }
		article.user { border-color: #4a9; }
		article.assistant { border-color: #48c; }
		article.tool-result { border-color: #c94; }
		article.report { border-color: #888c; opacity: .9; }
		pre { white-space: pre-wrap; overflow-wrap: anywhere; margin: .35rem 0; font-size: .9rem; }
		pre.tool { opacity: .85; }
		pre.error { color: #c33; }
		.markdown-body h1, .markdown-body h2, .markdown-body h3, .markdown-body h4 { font-size: 1.05rem; margin: .8rem 0 .35rem; }
		.markdown-body h1 { font-size: 1.2rem; }
		.markdown-body p { margin: .45rem 0; }
		.markdown-body ul, .markdown-body ol { margin: .45rem 0; padding-left: 1.4rem; }
		.markdown-body blockquote { margin: .5rem 0; padding-left: .8rem; border-left: 3px solid #8884; opacity: .85; }
		.markdown-body pre { background: #0001; padding: .5rem .65rem; border-radius: 4px; }
		.markdown-body code { background: #0001; padding: 0 .2rem; border-radius: 3px; }
		.markdown-body table { border-collapse: collapse; margin: .5rem 0; font-size: .9rem; }
		.markdown-body th, .markdown-body td { border: 1px solid #8884; padding: .2rem .45rem; }
		.markdown-body hr { border: 0; border-top: 1px solid #8884; margin: 1rem 0; }
		details { margin: .75rem 0; }
		img { max-width: 100%; }
		""";
}
