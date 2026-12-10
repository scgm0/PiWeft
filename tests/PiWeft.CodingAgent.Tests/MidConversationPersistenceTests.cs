using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 中段 system 发出去就落盘：内容没变就不再发，所以历史里只该出现一次。
public class MidConversationPersistenceTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-mid-" + Guid.NewGuid().ToString("N")[..8]);

	public MidConversationPersistenceTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private (CodingAgentSession Session, SessionManager Manager, ScriptedStreamFn Stream) Create()
	{
		var manager = SessionManager.InMemory(_root);
		var stream = new ScriptedStreamFn();
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = stream.Invoke,
			Session = manager,
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});
		return (session, manager, stream);
	}

	private static List<SystemMessage> MidConversationSystems(SessionManager manager) =>
		[.. manager.GetBranch().OfType<SessionMessageEntry>().Select(static entry => entry.Message).OfType<SystemMessage>()];

	/// 回放投影里的中段章节，跳过首条提示词。
	private static Dictionary<string, string?> EffectiveSections(CodingAgentSession session)
	{
		var sections = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var message in session.ProjectedMessages.Skip(1))
		{
			if (message is not SystemMessage { Sections: { Count: > 0 } patch })
			{
				continue;
			}

			foreach (var (name, value) in patch)
			{
				if (value is null)
				{
					sections.Remove(name);
				}
				else
				{
					sections[name] = value;
				}
			}
		}

		return sections;
	}

	/// 请求里的中段 system：首条是提示词，也会带 sections，不能算进来。
	private static SystemMessage MidConversationSystem(IReadOnlyList<Message> request) =>
		Assert.Single(request.Skip(1).OfType<SystemMessage>());

	[Fact]
	public async Task Prompt_PersistsTheMidConversationSystemMessageOnce()
	{
		var (session, manager, stream) = Create();
		using var _ = session;
		session.SetPlanMode(true);

		stream.EnqueueText("ok");
		await session.PromptAsync("hi");

		var persisted = Assert.Single(MidConversationSystems(manager));
		Assert.Contains("plan_mode", persisted.Sections!.Keys);
		// 首条提示词不落盘：库里只有这一条中段 system。
		Assert.Single(manager.GetBranch().OfType<SessionMessageEntry>(), static entry => entry.Message is SystemMessage);

		stream.EnqueueText("again");
		await session.PromptAsync("next");

		// 第二轮没有新的章节变化：不该再写一条。
		Assert.Single(MidConversationSystems(manager));
		Assert.Equal(2, stream.Requests.Count);
		// 落盘的那条在请求里原位出现，末尾仍是用户消息：不再重发。
		Assert.Contains("plan_mode", MidConversationSystem(stream.Requests[^1]).Sections!.Keys);
		Assert.Equal("next", Assert.IsType<UserMessage>(stream.Requests[^1][^1]).Content.Text);
	}

	[Fact]
	public async Task Prompt_WritesOnlyTheSectionsThatChanged()
	{
		var (session, manager, stream) = Create();
		using var _ = session;
		session.SetPlanMode(true);
		stream.EnqueueText("ok");
		await session.PromptAsync("hi");

		session.SetPlanMode(false);
		stream.EnqueueText("done");
		await session.PromptAsync("next");

		var systems = MidConversationSystems(manager);
		Assert.Equal(2, systems.Count);
		Assert.Contains("plan_mode", systems[0].Sections!.Keys);
		// 退出计划模式：撤回用 null 表达，第二条只带这一节。
		var retraction = Assert.Single(systems[1].Sections!);
		Assert.Equal("plan_mode", retraction.Key);
		Assert.Null(retraction.Value);
		// 撤回之后回放出的章节里不再有 plan_mode。
		Assert.False(EffectiveSections(session).ContainsKey("plan_mode"));
	}

	[Fact]
	public async Task ResumedSession_RetractsSectionsTheNewRunDoesNotEnable()
	{
		var dir = Path.Combine(_root, "sessions");
		var stream = new ScriptedStreamFn();
		string file;
		{
			var manager = SessionManager.Create(_root, dir);
			using var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = _root,
				Model = ScriptedSessions.Model(),
				StreamFn = stream.Invoke,
				Session = manager,
				Skills = [],
				PromptTemplates = [],
			});
			session.SetPlanMode(true);
			stream.EnqueueText("ok");
			await session.PromptAsync("hi");
			file = manager.SessionFile!;
		}

		var reopened = SessionManager.Open(file);
		Assert.Contains(reopened.BuildProjectedMessages(), static m => m is SystemMessage);

		var resumedStream = new ScriptedStreamFn();
		using var resumed = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = resumedStream.Invoke,
			Session = reopened,
			Skills = [],
			PromptTemplates = [],
		});
		resumedStream.EnqueueText("back");
		await resumed.PromptAsync("continue");

		// 新运行没开计划模式：落盘的那节被撤回，不再把正文重发一遍。
		var request = resumedStream.Requests[^1];
		var mid = request.Skip(1).OfType<SystemMessage>().ToList();
		Assert.Equal(2, mid.Count);
		var delta = mid[^1];
		Assert.Equal("plan_mode", Assert.Single(delta.Sections!).Key);
		Assert.Null(delta.Sections!["plan_mode"]);
	}

	[Fact]
	public async Task Prompt_SendsNoMidConversationSystemWhenNothingChanged()
	{
		var (session, manager, stream) = Create();
		using var _ = session;

		stream.EnqueueText("ok");
		await session.PromptAsync("hi");
		stream.EnqueueText("again");
		await session.PromptAsync("next");

		Assert.Empty(MidConversationSystems(manager));
		// 两次请求只差用户消息，投影里除首条提示词外没有 system。
		Assert.Single(session.ProjectedMessages.OfType<SystemMessage>());
		Assert.Empty(EffectiveSections(session));
	}
}