using System.Diagnostics;
using System.Threading.Channels;

namespace PiWeft.Ai;

/// 基于推送的异步事件流，并带一个最终结果。消费方用 <c>await foreach</c> 迭代，
/// 生产方用 <see cref="Push"/> 推送、用 <see cref="End"/> 结束。
public class EventStream<T, TResult> : IAsyncEnumerable<T>
{
	private readonly Channel<T> _channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
	{
		SingleReader = true,
		SingleWriter = false,
		AllowSynchronousContinuations = false,
	});

	private readonly TaskCompletionSource<TResult> _result =
		new(TaskCreationOptions.RunContinuationsAsynchronously);

	private readonly Func<T, bool> _isComplete;
	private readonly Func<T, TResult> _extractResult;
	private int _done;

	public EventStream(Func<T, bool> isComplete, Func<T, TResult> extractResult)
	{
		_isComplete = isComplete;
		_extractResult = extractResult;
	}

	public Task<TResult> Result => _result.Task;

	public bool IsDone => Volatile.Read(ref _done) != 0;

	public void Push(T @event)
	{
		if (IsDone)
		{
			return;
		}

		if (_isComplete(@event))
		{
			Interlocked.Exchange(ref _done, 1);
			_result.TrySetResult(_extractResult(@event));
			_channel.Writer.TryWrite(@event);
			_channel.Writer.TryComplete();
			return;
		}

		_channel.Writer.TryWrite(@event);
	}

	public void End()
	{
		if (Interlocked.Exchange(ref _done, 1) != 0)
		{
			return;
		}

		_channel.Writer.TryComplete();
	}

	public void End(TResult result)
	{
		if (Interlocked.Exchange(ref _done, 1) == 0)
		{
			_channel.Writer.TryComplete();
		}

		_result.TrySetResult(result);
	}

	public void Fail(Exception exception)
	{
		if (Interlocked.Exchange(ref _done, 1) == 0)
		{
			_channel.Writer.TryComplete(exception);
		}

		_result.TrySetException(exception);
	}

	public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
	{
		await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
		{
			yield return item;
		}
	}
}

/// 一次助手回复的事件流，同时负责计时：最终消息会带上 <c>durationMs</c>，
/// 用单调时钟从流创建时刻起算；若消息已自带该字段，或它的时间戳早于流创建，则不改动。
public sealed class AssistantMessageEventStream : EventStream<AssistantMessageEvent, AssistantMessage>
{
	private readonly long _startedAtWallClock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
	private readonly long _startedAtMonotonic = Stopwatch.GetTimestamp();
	private long _firstDelta;
	private long _firstText;
	private int _deltaCount;
	private readonly AcpTagStreamFilter _textTags = new();
	private readonly AcpTagStreamFilter _thinkingTags = new();
	private readonly DsmlTagStreamFilter _dsmlTags = new();
	private readonly DsmlTagStreamFilter _thinkingDsmlTags = new();
	private bool _dsmlChecked;
	private bool _thinkingDsmlChecked;
	private bool _dsmlEnabled;
	private bool _thinkingDsmlEnabled;
	// 虚拟模型包装流在后台任务里登记标记，AgentLoop 在消费端读取。
	private volatile bool _dsmlStripped;

	public AssistantMessageEventStream()
		: base(
			static e => e is DoneEvent or ErrorEvent,
			static e => e switch
			{
				DoneEvent done => done.Message,
				ErrorEvent error => error.Error,
				_ => throw new InvalidOperationException("Unexpected event type for final result"),
			})
	{
	}

	/// 流式阶段或最终消息里剥掉过 DeepSeek 的 DSML 工具标记；上层据此提示模型重发调用。
	public bool DsmlMarkupStripped => _dsmlStripped;

	/// 让包装流把内层流的清理结果登记到外层。
	public void MarkDsmlMarkupStripped() => _dsmlStripped = true;

	public new void Push(AssistantMessageEvent @event)
	{
		if (IsDone) return;
		switch (@event)
		{
			case TextStartEvent:
				_textTags.Reset();
				_dsmlTags.Reset();
				_dsmlChecked = false;
				_dsmlEnabled = false;
				break;
			case TextDeltaEvent { Delta.Length: > 0 } delta:
			{
				var text = _textTags.Push(delta.Delta);
				if (text.Length == 0)
				{
					return;
				}

				if (!_dsmlChecked)
				{
					_dsmlEnabled = DsmlMarkup.IsTarget(delta.Partial.Model, delta.Partial.Provider);
					_dsmlChecked = true;
				}

				if (_dsmlEnabled)
				{
					// 流式过滤只负责不让残片闪现；是否算作泄漏以最终消息清理结果为准，
					// 避免把正文里代码块示例的 DSML 误判成残片。
					text = _dsmlTags.Push(text);
					if (text.Length == 0)
					{
						return;
					}
				}

				if (!ReferenceEquals(text, delta.Delta))
				{
					@event = delta with { Delta = text };
				}

				_firstText = _firstText == 0 ? Stopwatch.GetTimestamp() : _firstText;
				_firstDelta = _firstDelta == 0 ? _firstText : _firstDelta;
				_deltaCount++;
				break;
			}
			case TextEndEvent end:
				_textTags.Reset();
				_dsmlTags.Reset();
				var textContent = AcpTags.Strip(end.Content);
				if (DsmlMarkup.IsTarget(end.Partial.Model, end.Partial.Provider))
				{
					var strippedContent = DsmlMarkup.Strip(textContent);
					if (!ReferenceEquals(strippedContent, textContent))
					{
						_dsmlStripped = true;
						textContent = strippedContent;
					}
				}

				if (!ReferenceEquals(textContent, end.Content))
				{
					@event = end with { Content = textContent };
				}
				break;
			case ThinkingStartEvent:
				_thinkingTags.Reset();
				_thinkingDsmlTags.Reset();
				_thinkingDsmlChecked = false;
				_thinkingDsmlEnabled = false;
				break;
			case ThinkingDeltaEvent { Delta.Length: > 0 } thinking:
			{
				var text = _thinkingTags.Push(thinking.Delta);
				if (text.Length == 0)
				{
					return;
				}

				if (!_thinkingDsmlChecked)
				{
					_thinkingDsmlEnabled = DsmlMarkup.IsTarget(thinking.Partial.Model, thinking.Partial.Provider);
					_thinkingDsmlChecked = true;
				}

				if (_thinkingDsmlEnabled)
				{
					text = _thinkingDsmlTags.Push(text);
					if (text.Length == 0)
					{
						return;
					}
				}

				if (!ReferenceEquals(text, thinking.Delta))
				{
					@event = thinking with { Delta = text };
				}

				_firstDelta = _firstDelta == 0 ? Stopwatch.GetTimestamp() : _firstDelta;
				_deltaCount++;
				break;
			}
			case ThinkingEndEvent thinkingEnd:
				_thinkingTags.Reset();
				_thinkingDsmlTags.Reset();
				var thinkingContent = AcpTags.Strip(thinkingEnd.Content);
				if (DsmlMarkup.IsTarget(thinkingEnd.Partial.Model, thinkingEnd.Partial.Provider))
				{
					var strippedThinking = DsmlMarkup.Strip(thinkingContent);
					if (!ReferenceEquals(strippedThinking, thinkingContent))
					{
						_dsmlStripped = true;
						thinkingContent = strippedThinking;
					}
				}

				if (!ReferenceEquals(thinkingContent, thinkingEnd.Content))
				{
					@event = thinkingEnd with { Content = thinkingContent };
				}
				break;
			case DoneEvent done:
				_textTags.Reset();
				_thinkingTags.Reset();
				_dsmlTags.Reset();
				_thinkingDsmlTags.Reset();
				var doneMessage = AcpTags.Clean(done.Partial);
				var dsmlDone = DsmlMarkup.Clean(doneMessage);
				if (!ReferenceEquals(dsmlDone, doneMessage))
				{
					doneMessage = dsmlDone;
					_dsmlStripped = true;
				}

				if (!ReferenceEquals(doneMessage, done.Partial))
				{
					@event = done with { Partial = doneMessage };
				}

				Time(doneMessage);
				break;
			case ErrorEvent error:
				_textTags.Reset();
				_thinkingTags.Reset();
				_dsmlTags.Reset();
				_thinkingDsmlTags.Reset();
				var errorMessage = AcpTags.Clean(error.Partial);
				var dsmlError = DsmlMarkup.Clean(errorMessage);
				if (!ReferenceEquals(dsmlError, errorMessage))
				{
					errorMessage = dsmlError;
					_dsmlStripped = true;
				}

				if (!ReferenceEquals(errorMessage, error.Partial))
				{
					@event = error with { Partial = errorMessage };
				}

				Time(errorMessage);
				break;
		}

		base.Push(@event);
	}

	public new void End(AssistantMessage result)
	{
		_textTags.Reset();
		_thinkingTags.Reset();
		_dsmlTags.Reset();
		_thinkingDsmlTags.Reset();
		if (!IsDone)
		{
			result = AcpTags.Clean(result);
			var dsmlResult = DsmlMarkup.Clean(result);
			if (!ReferenceEquals(dsmlResult, result))
			{
				result = dsmlResult;
				_dsmlStripped = true;
			}

			Time(result);
		}

		base.End(result);
	}

	private void Time(AssistantMessage message)
	{
		// Historical/scripted results keep their original timing, including missing fields.
		if (message.DurationMs is not null || message.Timestamp < _startedAtWallClock)
		{
			return;
		}

		var ended = Stopwatch.GetTimestamp();
		message.DurationMs = Stopwatch.GetElapsedTime(_startedAtMonotonic, ended).TotalMilliseconds;
		var firstContent = _firstText != 0 ? _firstText : _firstDelta;
		if (firstContent != 0)
		{
			message.FirstTokenMs ??= Stopwatch.GetElapsedTime(_startedAtMonotonic, firstContent).TotalMilliseconds;
			message.StreamingDurationMs ??= Stopwatch.GetElapsedTime(_firstDelta, ended).TotalMilliseconds;
			message.DeltaCount ??= _deltaCount > 0 ? _deltaCount : null;
		}
	}
}
