using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 折叠区间的图片引用。图片本身留不上摘要，但至少要留下可解压的消息引用，
/// 模型才知道「这里曾有图」，需要时能 decompress 对应块拿回原消息。
/// </summary>
internal static class FoldMediaRefs
{
	public const string Marker = "MEDIA REFS (verbatim re-access handles — preserve when distilling):";

	public static string Apply(string summary, IReadOnlyList<string> refs)
	{
		var baseText = Strip(summary).TrimEnd();
		if (refs.Count == 0)
		{
			return baseText;
		}

		var section = Marker + "\n" + string.Join("\n", refs.Select(static reference => "- " + reference));
		return baseText.Length == 0 ? section : baseText + "\n\n" + section;
	}

	public static IReadOnlyList<string> Collect(
		IEnumerable<FoldItem> directItems,
		IEnumerable<FoldBlock> consumedBlocks)
	{
		var refs = new List<string>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		void Add(string reference)
		{
			if (reference.Length > 0 && seen.Add(reference))
			{
				refs.Add(reference);
			}
		}

		foreach (var item in directItems)
		{
			if (HasImage(item.Message))
			{
				Add("[image: " + (item.Ref ?? item.Id) + "]");
			}
		}

		foreach (var block in consumedBlocks)
		{
			foreach (var reference in Parse(block.Summary))
			{
				Add(reference);
			}
		}

		return refs;
	}

	public static IReadOnlyList<string> Parse(string summary) => FoldSections.BulletBodies(summary, Marker);

	private static string Strip(string summary) => FoldSections.Strip(summary, Marker);

	private static bool HasImage(Message? message) => message switch
	{
		UserMessage user => HasImage(user.Content),
		AssistantMessage assistant => assistant.Content.Any(static block => block is ImageContent),
		ToolResultMessage result => result.Content.Any(static block => block is ImageContent),
		CustomMessage custom => HasImage(custom.Content),
		_ => false,
	};

	private static bool HasImage(MessageContent content) =>
		!content.IsText && content.Blocks is { } blocks && blocks.Any(static block => block is ImageContent);
}
