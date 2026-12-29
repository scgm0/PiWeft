using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;

namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	private int _loadingAttachments;

	private readonly List<string> _loadingAttachmentPaths = [];

	private void OnFilesDragOver(DragEventArgs e)
	{
		e.Accepted = !_disposed && ComposerDrop.CanAccept(e.Data) && (e.AllowedEffects & DragDropEffects.Copy) != 0;
		e.Effect = e.Accepted ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	private void OnFilesDropped(DragEventArgs e)
	{
		OnFilesDragOver(e);
		if (!e.Accepted) return;
		// A format being advertised doesn't guarantee it contains a usable file or image.
		e.Accepted = false;
		e.Effect = DragDropEffects.None;
		var paths = ComposerDrop.Paths(e.Data, Session.WorkingDirectory);
		if (paths.Count > 0)
		{
			e.Accepted = true;
			e.Effect = DragDropEffects.Copy;
			_ = AddFilesAsync(paths);
			FocusComposer();
			return;
		}
		try
		{
			if (ComposerDrop.RawImage(e.Data) is not { } image) return;
			e.Accepted = true;
			e.Effect = DragDropEffects.Copy;
			AddImage(image.Path, image.Content);
			FocusComposer();
		}
		catch (IOException) { NotifyError(Strings.AttachmentLimit); }
	}


	internal async Task AddFilesAsync(IReadOnlyList<string> paths)
	{
		if (_disposed) return;
		var references = paths.Where(path => Directory.Exists(path) || !ComposerDrop.IsImage(path))
			.Select(ComposerDrop.Reference).ToArray();
		if (references.Length > 0)
		{
			var start = Math.Clamp(_composer.SelectionStart, 0, _composer.Text.Length);
			var length = Math.Clamp(_composer.SelectionLength, 0, _composer.Text.Length - start);
			var insertion = " " + string.Join(" ", references) + " ";
			SetComposerTextUndoable(_composer.Text.Remove(start, length).Insert(start, insertion), start + insertion.Length);
		}
		var images = paths.Where(path => File.Exists(path) && ComposerDrop.IsImage(path)).ToArray();
		_loadingAttachments++;
		if (images.Length > 0)
		{
			_loadingAttachmentPaths.AddRange(images);
			RefreshAttachments();
		}

		try
		{
			foreach (var path in images)
			{
				try
				{
					var content = await ComposerDrop.ReadImageAsync(path).ConfigureAwait(false);
					Dispatch(() =>
					{
						if (_disposed) return;
						_loadingAttachmentPaths.Remove(path);
						AddImage(path, content);
						RefreshAttachments();
					});
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
				{
					Dispatch(() =>
					{
						if (_disposed) return;
						_loadingAttachmentPaths.Remove(path);
						RefreshAttachments();
						NotifyError(Strings.AttachmentReadFailed);
					});
				}
			}
		}
		finally
		{
			Dispatch(() =>
			{
				_loadingAttachments--;
				// 只收回本次的占位路径：并发拖入另一组图片时，清空共享列表会让仍在读取的占位提前消失。
				var changed = false;
				foreach (var path in images)
				{
					changed |= _loadingAttachmentPaths.Remove(path);
				}
				if (_disposed || !changed) return;
				RefreshAttachments();
			});
		}
	}

	private void AddImage(string path, ImageContent content)
	{
		if (_disposed || _attachments.Any(item => ComposerDrop.PathComparer.Equals(item.Path, path))) return;
		var total = _attachments.Sum(item => item.Content.DataLength * 3L / 4);
		if (_attachments.Count >= ComposerDrop.MaxImages || total + content.DataLength * 3L / 4 > ComposerDrop.MaxTotalBytes)
		{
			NotifyError(Strings.AttachmentLimit);
			return;
		}
		_attachments.Add((path, content));
		RefreshAttachments();
	}
}
