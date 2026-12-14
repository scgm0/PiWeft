using System.Globalization;
using System.Text;

namespace PiWeft.CodingAgent.Stats;

public static partial class UsageStats
{
	public sealed partial class ScanState
	{
		/// <summary>落盘格式版本。字段增删必须 +1：旧文件直接作废，不要尝试迁移。</summary>
		private const int StateVersion = 1;

		private const int MaxFilesOnDisk = 200_000;

		private static ReadOnlySpan<byte> StateMagic => "PWUS"u8;

		private bool _dirty;
		private bool _loaded;

		/// <summary>agent 目录下的默认中间态文件。</summary>
		public static string DefaultStatePath() =>
			Path.Combine(Session.SessionPaths.GetAgentDir(), "cache", "usage-stats-state.bin");

		/// <summary>首次扫描前把上次的聚合读回来；读失败一律当成没有，静默走全量。</summary>
		internal void EnsureLoaded()
		{
			if (_loaded)
			{
				return;
			}

			_loaded = true;
			if (StatePath is not { Length: > 0 } path)
			{
				return;
			}

			try
			{
				if (TryRead(path))
				{
					_dirty = false;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				_files.Clear();
				_dirty = false;
			}
		}

		/// <summary>只有集合真的变过才写：轮询刷新时文件都没动，不该每分钟磨一次盘。</summary>
		internal void PersistIfDirty()
		{
			if (!_dirty || _loaded is false || StatePath is not { Length: > 0 } path)
			{
				return;
			}

			try
			{
				Write(path);
				_dirty = false;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				// 写不进去不影响这次扫描的结果；下次有变化再试。
			}
		}

		private bool TryRead(string path)
		{
			if (!File.Exists(path))
			{
				return false;
			}

			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, FileOptions.SequentialScan);
			using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
			Span<byte> magic = stackalloc byte[4];
			if (reader.Read(magic) != magic.Length || !magic.SequenceEqual(StateMagic) || reader.ReadInt32() != StateVersion)
			{
				return false;
			}

			// 参数不同意味着聚合口径不同：宁可全量重扫，也不能把两套数字混在一起。
			if (!string.Equals(reader.ReadString(), _root, StringComparison.Ordinal) ||
				!string.Equals(reader.ReadString(), _timeZoneId, StringComparison.Ordinal) ||
				!string.Equals(reader.ReadString(), _since?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal) ||
				reader.ReadInt32() != _maxLineBytes)
			{
				return false;
			}

			var count = reader.ReadInt32();
			if (count < 0 || count > MaxFilesOnDisk)
			{
				return false;
			}

			_files.Clear();
			for (var index = 0; index < count; index++)
			{
				var filePath = reader.ReadString();
				_files[filePath] = ReadFileScan(reader);
			}

			return true;
		}

		private void Write(string path)
		{
			var directory = Path.GetDirectoryName(path);
			if (directory is { Length: > 0 })
			{
				Directory.CreateDirectory(directory);
			}

			// 先写临时文件再换名：别的进程读到的要么是旧文件，要么是完整的新文件。
			var temp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
			try
			{
				using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write,
					FileShare.None, bufferSize: 64 * 1024, FileOptions.SequentialScan))
				using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
				{
					writer.Write(StateMagic);
					writer.Write(StateVersion);
					writer.Write(_root ?? string.Empty);
					writer.Write(_timeZoneId ?? string.Empty);
					writer.Write(_since?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
					writer.Write(_maxLineBytes);
					writer.Write(_files.Count);
					foreach (var (filePath, scan) in _files)
					{
						writer.Write(filePath);
						WriteFileScan(writer, scan);
					}
				}

				File.Move(temp, path, overwrite: true);
			}
			finally
			{
				if (File.Exists(temp))
				{
					try
					{
						File.Delete(temp);
					}
					catch (IOException)
					{
						// 临时文件清不掉不影响结果，下次写入会换一个进程号。
					}
				}
			}
		}

		private static void WriteFileScan(BinaryWriter writer, FileScan scan)
		{
			writer.Write(scan.Length);
			writer.Write(scan.LastWriteTicks);
			writer.Write(scan.Boundary);
			writer.Write(scan.BoundaryHash);
			writer.Write(scan.HeadHash);
			writer.Write(scan.Project);
			writer.Write(scan.IsSubagent);
			writer.Write(scan.Turns);
			WriteTimestamp(writer, scan.Start);
			WriteTimestamp(writer, scan.End);
			writer.Write(scan.HasDurations);

			var spans = scan.Active.Spans;
			writer.Write(spans.Length);
			foreach (var (start, end) in spans)
			{
				writer.Write(start);
				writer.Write(end);
			}

			writer.Write(scan.SessionDates.Count);
			foreach (var date in scan.SessionDates)
			{
				writer.Write(date.DayNumber);
			}

			writer.Write(scan.TurnsByDay.Count);
			foreach (var (date, turns) in scan.TurnsByDay)
			{
				writer.Write(date.DayNumber);
				writer.Write(turns);
			}

			writer.Write(scan.Days.Count);
			foreach (var (date, byModel) in scan.Days)
			{
				writer.Write(date.DayNumber);
				writer.Write(byModel.Count);
				foreach (var (key, bucket) in byModel)
				{
					writer.Write(key.Provider);
					writer.Write(key.Model);
					WriteBucket(writer, bucket);
				}
			}

			writer.Write(scan.Undated.Count);
			foreach (var (key, bucket) in scan.Undated)
			{
				writer.Write(key.Provider);
				writer.Write(key.Model);
				WriteBucket(writer, bucket);
			}
		}

		private static FileScan ReadFileScan(BinaryReader reader)
		{
			var scan = new FileScan
			{
				Length = reader.ReadInt64(),
				LastWriteTicks = reader.ReadInt64(),
				Boundary = reader.ReadInt64(),
				BoundaryHash = reader.ReadUInt64(),
				HeadHash = reader.ReadUInt64(),
				Project = reader.ReadString(),
				IsSubagent = reader.ReadBoolean(),
				Turns = reader.ReadInt32(),
				Start = ReadTimestamp(reader),
				End = ReadTimestamp(reader),
				HasDurations = reader.ReadBoolean(),
			};

			var spanCount = ReadCount(reader);
			for (var index = 0; index < spanCount; index++)
			{
				scan.Active.Add(reader.ReadDouble(), reader.ReadDouble());
			}

			var dateCount = ReadCount(reader);
			for (var index = 0; index < dateCount; index++)
			{
				scan.SessionDates.Add(DateOnly.FromDayNumber(reader.ReadInt32()));
			}

			var turnDayCount = ReadCount(reader);
			for (var index = 0; index < turnDayCount; index++)
			{
				var day = DateOnly.FromDayNumber(reader.ReadInt32());
				scan.TurnsByDay[day] = reader.ReadInt32();
			}

			var dayCount = ReadCount(reader);
			for (var index = 0; index < dayCount; index++)
			{
				var date = DateOnly.FromDayNumber(reader.ReadInt32());
				var modelCount = ReadCount(reader);
				var byModel = new Dictionary<ModelKey, Bucket>(modelCount);
				for (var model = 0; model < modelCount; model++)
				{
					var key = new ModelKey(reader.ReadString(), reader.ReadString());
					byModel[key] = ReadBucket(reader);
				}

				scan.Days[date] = byModel;
			}

			var undatedCount = ReadCount(reader);
			for (var index = 0; index < undatedCount; index++)
			{
				var key = new ModelKey(reader.ReadString(), reader.ReadString());
				scan.Undated[key] = ReadBucket(reader);
			}

			return scan;
		}

		/// <summary>读取前先卡上限：损坏的文件可能给出天文数字，别让它在循环里分配。</summary>
		private static int ReadCount(BinaryReader reader)
		{
			var count = reader.ReadInt32();
			if (count is < 0 or > MaxFilesOnDisk)
			{
				throw new InvalidDataException("usage stats state count out of range");
			}

			return count;
		}

		private static void WriteTimestamp(BinaryWriter writer, DateTimeOffset? value)
		{
			writer.Write(value.HasValue);
			if (value is { } stamp)
			{
				writer.Write(stamp.Ticks);
				writer.Write((short)stamp.Offset.TotalMinutes);
			}
		}

		private static DateTimeOffset? ReadTimestamp(BinaryReader reader) =>
			reader.ReadBoolean()
				? new DateTimeOffset(reader.ReadInt64(), TimeSpan.FromMinutes(reader.ReadInt16()))
				: null;

		private static void WriteBucket(BinaryWriter writer, Bucket bucket)
		{
			writer.Write(bucket.Input);
			writer.Write(bucket.Output);
			writer.Write(bucket.CacheRead);
			writer.Write(bucket.CacheWrite);
			writer.Write(bucket.Reasoning);
			writer.Write(bucket.Turns);
			writer.Write(bucket.ReportedTokens);
			writer.Write(bucket.Messages);
			writer.Write(bucket.Cost);
			writer.Write(bucket.RecordedCost);
			writer.Write(bucket.EstimatedCost);
			writer.Write(bucket.CacheSaving);
			writer.Write(bucket.UnpricedInput);
			writer.Write(bucket.UnpricedOutput);
			writer.Write(bucket.UnpricedCacheRead);
			writer.Write(bucket.UnpricedCacheWrite);
		}

		private static Bucket ReadBucket(BinaryReader reader)
		{
			// 读的顺序必须与 WriteBucket 一致：token 五桶 → 轮次 → 回报总数 → 消息数。
			var bucket = new Bucket();
			bucket.Restore(
				input: reader.ReadInt64(),
				output: reader.ReadInt64(),
				cacheRead: reader.ReadInt64(),
				cacheWrite: reader.ReadInt64(),
				reasoning: reader.ReadInt64(),
				turns: reader.ReadInt64(),
				reportedTokens: reader.ReadInt64(),
				messages: reader.ReadInt64(),
				cost: reader.ReadDouble(),
				recordedCost: reader.ReadDouble(),
				estimatedCost: reader.ReadDouble(),
				cacheSaving: reader.ReadDouble(),
				unpricedInput: reader.ReadInt64(),
				unpricedOutput: reader.ReadInt64(),
				unpricedCacheRead: reader.ReadInt64(),
				unpricedCacheWrite: reader.ReadInt64());
			return bucket;
		}
	}
}
