using Aprillz.MewUI;
using Aprillz.MewUI.Platform;
using Xunit;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class PrimarySelectionTests : IDisposable
{
	private readonly IClipboardService? _previous = PrimarySelectionText.Service;

	[Fact]
	public void MarkdownSelectionPublishesToPrimaryAndClearingKeepsTheLastText()
	{
		var primary = new FakeClipboard();
		PrimarySelectionText.Service = primary;
		var view = MarkdownViews.Create(14);
		view.Source = "first 中文 second";
		view.Measure(new Size(520, 400));
		view.Arrange(new Rect(0, 0, 520, 400));

		view.SelectAll();
		Assert.Equal("first 中文 second", primary.Text);
		Assert.Equal(1, primary.WriteCount);

		view.ClearSelection();
		Assert.Equal(1, primary.WriteCount);
	}

	[Fact]
	public void EmptyAndOversizedPublishesDoNotTouchTheSelection()
	{
		var primary = new FakeClipboard();
		PrimarySelectionText.Service = primary;
		PrimarySelectionText.Publish("");
		PrimarySelectionText.Publish(null);
		PrimarySelectionText.Publish(new string('x', PrimarySelectionText.MaxCharacters + 1));
		Assert.Equal(0, primary.WriteCount);
	}

	[Fact]
	public async Task ReadReturnsPlatformTextAndTreatsCancellationAsEmpty()
	{
		var primary = new DeferredClipboard();
		PrimarySelectionText.Service = primary;
		var read = PrimarySelectionText.ReadAsync();
		Assert.False(read.IsCompleted);
		primary.Complete("外部 PRIMARY\nsecond line");
		Assert.Equal("外部 PRIMARY\nsecond line", await read);

		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		Assert.Null(await PrimarySelectionText.ReadAsync(cancelled.Token));
	}

	public void Dispose() => PrimarySelectionText.Service = _previous;

	private sealed class FakeClipboard : IClipboardService
	{
		public string Text { get; private set; } = string.Empty;
		public int WriteCount { get; private set; }

		public bool TrySetText(string text)
		{
			Text = text;
			WriteCount++;
			return true;
		}

		public bool TryGetText(out string text)
		{
			text = Text;
			return Text.Length > 0;
		}
	}

	private sealed class DeferredClipboard : IClipboardService
	{
		private readonly TaskCompletionSource<string?> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool TrySetText(string text) => false;

		public bool TryGetText(out string text)
		{
			text = string.Empty;
			return false;
		}

		public ValueTask<string?> GetTextAsync(CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return new ValueTask<string?>(_pending.Task.WaitAsync(cancellationToken));
		}

		public void Complete(string text) => _pending.SetResult(text);
	}
}
