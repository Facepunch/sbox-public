namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Byte offsets work across primitive array types.
	/// </summary>
	[TestMethod]
	public void ScriptsCopyBufferBytes()
	{
		Check( """
			var ints = new int[2];
			var bytes = new byte[2];
			System.Buffer.SetByte(ints, 3, (byte)85);
			System.Buffer.BlockCopy(ints, 3, bytes, 1, 1);
			return System.Buffer.ByteLength(ints) == 8 && System.Buffer.GetByte(bytes, 1) == 85;
			""" );
	}

	/// <summary>
	/// Native span arguments preserve the slice boundaries and share the caller's storage.
	/// </summary>
	[TestMethod]
	public void ScriptsReadAndWriteEndianSlices()
	{
		byte[] bytes = [99, 0, 0, 98];
		var slice = System.MemoryExtensions.AsSpan( bytes, 1, 2 );
		var writer = Game.Scripting.CreateScript( "short value = 258; System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(output, value);" );
		Assert.IsTrue( writer.With( "output", slice ).Run(), writer.LastError?.Message );
		CollectionAssert.AreEqual( new byte[] { 99, 1, 2, 98 }, bytes );

		var reader = Game.Scripting.CreateScript( "return System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(input);" );
		System.ReadOnlySpan<byte> input = slice;
		Assert.AreEqual( (short)258, reader.With( "input", input ).RunAndReturn<short>(), reader.LastError?.Message );
		Assert.AreEqual( (short)258, reader.With( "input", slice ).RunAndReturn<short>(), reader.LastError?.Message );

		Assert.IsFalse( writer.With( "output", input ).Run() );
		Assert.IsFalse( writer.With( "output", slice[..1] ).Run() );
		CollectionAssert.AreEqual( new byte[] { 99, 1, 2, 98 }, bytes );
	}

	/// <summary>
	/// Big- and little-endian operations read and write the original byte array.
	/// </summary>
	[TestMethod]
	public void ScriptsReadAndWriteEndianValues()
	{
		Check( """
			using System.Buffers.Binary;
			var bytes = new byte[4];
			BinaryPrimitives.WriteInt32BigEndian(bytes, 16909060);
			if (bytes[0] != 1 || bytes[3] != 4)
			{
			    return false;
			}
			var reversed = BinaryPrimitives.ReadInt32LittleEndian(bytes);
			return reversed == BinaryPrimitives.ReverseEndianness(16909060) && BinaryPrimitives.ReadInt32BigEndian(bytes) == 16909060;
			""" );
	}

	/// <summary>
	/// A mutable slice edits the supplied storage and a read-only slice retains its bounds.
	/// </summary>
	[TestMethod]
	public void ScriptsSliceBorrowedBytes()
	{
		byte[] bytes = [9, 0, 0, 8];
		var writer = Game.Scripting.CreateScript( """
			short value = 258;
			BinaryPrimitives.WriteInt16BigEndian(input.Slice(1, 2), value);
			""" );
		Assert.IsTrue( writer.With( "input", System.MemoryExtensions.AsSpan( bytes ) ).Run(), writer.LastError?.Message );
		CollectionAssert.AreEqual( new byte[] { 9, 1, 2, 8 }, bytes );

		System.ReadOnlySpan<byte> input = bytes;
		var reader = Game.Scripting.CreateScript( "return input.Slice(1).Slice(0, 2).ToArray();" );
		CollectionAssert.AreEqual( new byte[] { 1, 2 }, reader.With( "input", input ).RunAndReturn<byte[]>(), reader.LastError?.Message );
		var named = Game.Scripting.CreateScript( "return input.Slice(length: 1, start: 2).ToArray();" );
		CollectionAssert.AreEqual( new byte[] { 2 }, named.With( "input", input ).RunAndReturn<byte[]>(), named.LastError?.Message );
		var escape = Game.Scripting.CreateScript( "return input.Slice(1);" );
		Assert.IsFalse( escape.With( "input", input ).Run() );
		var invalid = Game.Scripting.CreateScript( "return input.Slice(3, 2).ToArray();" );
		Assert.IsFalse( invalid.With( "input", input ).Run() );
	}

	/// <summary>
	/// Array-backed memory slices observe changes to their source and copy only their visible bytes.
	/// </summary>
	[TestMethod]
	public void ScriptsUseByteMemoryViews()
	{
		Check( """
			var data = new byte[4];
			var memory = new System.Memory<byte>(data, 1, 2);
			System.ReadOnlyMemory<byte> read = memory;
			data[2] = (byte)7;
			return memory.Length == 2 && !read.IsEmpty && read.Slice(1).ToArray()[0] == 7 && memory.Slice(2, 0).IsEmpty;
			""" );
	}

	/// <summary>
	/// Segment offsets are relative to the original array and the copied segment excludes adjacent bytes.
	/// </summary>
	[TestMethod]
	public void ScriptsSliceByteArraySegments()
	{
		Check( """
			var data = new byte[5];
			var part = new System.ArraySegment<byte>(data, 1, 3).Slice(1, 2);
			data[2] = (byte)9;
			return part.Offset == 2 && part.Count == 2 && part.Array == data && part.ToArray()[0] == 9;
			""" );
	}

	/// <summary>
	/// A script forwards cancellation to the stream and can copy the same bytes with an active token.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsCancelStreamCopies()
	{
		using var source = new System.IO.MemoryStream( [1, 2, 3] );
		using var destination = new System.IO.MemoryStream();
		var script = Game.Scripting.CreateScript( "return source.CopyToAsync(destination, token);" );
		script.SetArgument( "source", source );
		script.SetArgument( "destination", destination );
		script.SetArgument( "token", new System.Threading.CancellationToken( true ) );
		var cancelled = script.RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNull( script.LastError, script.LastError?.Message );
		Assert.IsTrue( cancelled.IsCanceled );
		Assert.AreEqual( 0L, destination.Length );

		script.SetArgument( "source", source );
		script.SetArgument( "destination", destination );
		script.SetArgument( "token", System.Threading.CancellationToken.None );
		await script.RunAndReturn<System.Threading.Tasks.Task>();
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, destination.ToArray() );
	}

	/// <summary>
	/// File errors retain their filename and malformed JSON can be handled separately.
	/// </summary>
	[TestMethod]
	public void ScriptsHandleTypedDataFailures()
	{
		Check( """
			using System.IO;
			using System.Text.Json;
			var file = new FileNotFoundException("Missing save", "save.json");
			if (file.FileName != "save.json")
			{
			    return false;
			}
			try
			{
			    JsonDocument.Parse("{");
			}
			catch (JsonException error)
			{
			    return error.LineNumber == 0 && error.Message.Length > 0;
			}
			return false;
			""" );
	}

	/// <summary>
	/// Single and double values use the specified IEEE byte order in both directions.
	/// </summary>
	[TestMethod]
	public void ScriptsConvertFloatByteOrder()
	{
		Check( """
			using System.Buffers.Binary;
			var bytes = new byte[8];
			BinaryPrimitives.WriteSingleBigEndian(bytes, 1.0f);
			if (bytes[0] != 63 || bytes[1] != 128 || BinaryPrimitives.ReadSingleBigEndian(bytes) != 1.0f)
			{
			    return false;
			}
			BinaryPrimitives.WriteDoubleLittleEndian(bytes, -2.0);
			return bytes[7] == 192 && BinaryPrimitives.ReadDoubleLittleEndian(bytes) == -2.0;
			""" );
	}

	/// <summary>
	/// A ZIP entry retains its selected timestamp after the archive is saved and reopened.
	/// </summary>
	[TestMethod]
	public void ScriptsPreserveZipEntryTimes()
	{
		Check( """
			using System.IO.Compression;
			var stream = new System.IO.MemoryStream();
			var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
			var entry = zip.CreateEntry("data", CompressionLevel.Fastest);
			var time = System.DateTimeOffset.FromUnixTimeSeconds(1609459200L);
			entry.LastWriteTime = time;
			zip.Dispose();
			stream.Position = 0L;
			var reopened = new ZipArchive(stream);
			var stored = reopened.GetEntry("data").LastWriteTime;
			return stored.ToString("yyyy-MM-dd HH:mm:ss") == time.ToString("yyyy-MM-dd HH:mm:ss");
			""" );
	}

	/// <summary>
	/// Array and memory views preserve offsets, share writes, and allow empty suffixes.
	/// </summary>
	[TestMethod]
	public void ScriptsBorrowByteViews()
	{
		Check( """
			var bytes = new byte[5];
			var memory = new System.Memory<byte>(bytes, 1, 3);
			System.ReadOnlyMemory<byte> read = memory;
			short n = 258;
			BinaryPrimitives.WriteInt16BigEndian(memory.Span, n);
			return BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(1, 2)) == n && read.Span.ToArray()[1] == 2 && bytes.AsSpan(5).IsEmpty && bytes.AsSpan().Length == 5;
			""" );
	}

	/// <summary>
	/// Copies preserve slice boundaries and a failed short copy leaves its destination intact.
	/// </summary>
	[TestMethod]
	public void ScriptsFillClearAndCopyBorrowedBytes()
	{
		Check( """
			var data = new byte[6];
			var source = new System.Memory<byte>(data, 0, 2);
			var dest = new System.Memory<byte>(data, 3, 2);
			byte fill = 7;
			source.Span.Fill(fill);
			System.ReadOnlyMemory<byte> read = source;
			read.Span.CopyTo(dest.Span);
			var shortCopy = read.Span.TryCopyTo(dest.Span.Slice(0, 1));
			source.Span.Clear();
			return !shortCopy && data[0] == 0 && data[2] == 0 && data[3] == 7 && data[4] == 7 && data[5] == 0;
			""" );
	}

	/// <summary>
	/// Multi-byte signed values round-trip through the sandbox binary reader.
	/// </summary>
	[TestMethod]
	public void ScriptsRoundTripSevenBitIntegers()
	{
		Check( """
			var stream = new System.IO.MemoryStream();
			var writer = new System.IO.BinaryWriter(stream);
			writer.Write7BitEncodedInt(128);
			writer.Write7BitEncodedInt64(-1L);
			writer.Flush();
			if (stream.Length != 12)
			{
			    return false;
			}
			stream.Position = 0;
			var reader = new System.IO.BinaryReader(stream);
			return reader.Read7BitEncodedInt() == 128 && reader.Read7BitEncodedInt64() == -1L;
			""" );
	}

	/// <summary>
	/// Stream hashing starts at the current position and consumes the remaining bytes.
	/// </summary>
	[TestMethod]
	public void ScriptsHashRemainingStreamBytes()
	{
		Check( """
			var bytes = new byte[] { 7, 97, 98, 99 };
			var stream = new System.IO.MemoryStream(bytes);
			stream.Position = 1;
			var hash = System.Security.Cryptography.SHA256.HashData(stream);
			return System.BitConverter.ToString(hash) == "BA-78-16-BF-8F-01-CF-EA-41-41-40-DE-5D-AE-22-23-B0-03-61-A3-96-17-7A-9C-B4-10-FF-61-F2-00-15-AD" && stream.Position == 4;
			""" );
	}

	/// <summary>
	/// Decoding respects byte slice boundaries and multi-byte UTF-8 characters.
	/// </summary>
	[TestMethod]
	public void ScriptsDecodeBorrowedUtf8()
	{
		Check( """
			var bytes = System.Text.Encoding.UTF8.GetBytes("a☃z");
			return System.Text.Encoding.UTF8.GetString(bytes.AsSpan(1, 3)) == "☃";
			""" );
	}

	/// <summary>
	/// Exact reads respect buffer boundaries and report truncated records.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsReadExactStreamRecords()
	{
		using var stream = new System.IO.MemoryStream( new byte[] { 1, 2, 3, 4 } );
		byte[] bytes = [9, 9, 9, 9];
		var first = Game.Scripting.CreateScript( "stream.ReadExactly(bytes, 1, 2);" );
		Assert.IsTrue( first.With( "stream", stream ).With( "bytes", bytes ).Run(), first.LastError?.Message );
		CollectionAssert.AreEqual( new byte[] { 9, 1, 2, 9 }, bytes );

		var read = Game.Scripting.CreateScript( "return stream.ReadExactlyAsync(memory, token).AsTask();" );
		var task = read.With( "stream", stream ).With( "memory", new System.Memory<byte>( bytes, 1, 2 ) )
			.With( "token", System.Threading.CancellationToken.None ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( task, read.LastError?.Message );
		await task;
		CollectionAssert.AreEqual( new byte[] { 9, 3, 4, 9 }, bytes );

		stream.Position = 0;
		var arrayRead = Game.Scripting.CreateScript( "return stream.ReadExactlyAsync(bytes, 0, 1, token).AsTask();" );
		var pending = arrayRead.With( "stream", stream ).With( "bytes", bytes ).With( "token", System.Threading.CancellationToken.None ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( pending, arrayRead.LastError?.Message );
		await pending;
		Assert.AreEqual( (byte)1, bytes[0] );
		stream.Position = stream.Length;

		var shortRead = Game.Scripting.CreateScript( "try { stream.ReadExactly(bytes, 0, 1); } catch (System.IO.EndOfStreamException) { return true; } return false;" );
		Assert.IsTrue( shortRead.With( "stream", stream ).With( "bytes", bytes ).RunAndReturn<bool>(), shortRead.LastError?.Message );
	}

	/// <summary>
	/// Writing and reading spans only touch the visible bytes.
	/// </summary>
	[TestMethod]
	public void ScriptsTransferStreamSlices()
	{
		Check( """
			var stream = new System.IO.MemoryStream();
			var bytes = new byte[] { 9, 1, 2, 8 };
			stream.Write(bytes.AsSpan(1, 2));
			stream.Position = 0;
			var dest = new byte[] { 7, 7, 7, 7 };
			var count = stream.Read(dest.AsSpan(1, 2));
			return count == 2 && dest[0] == 7 && dest[1] == 1 && dest[2] == 2 && dest[3] == 7;
			""" );
	}

	/// <summary>
	/// Mutable and read-only byte views compare only their visible sequence.
	/// </summary>
	[TestMethod]
	public void ScriptsCompareByteSpans()
	{
		Check( """
			var bytes = new byte[] { 9, 1, 2, 3 };
			var value = bytes.AsSpan(1, 3);
			var mem = new System.ReadOnlyMemory<byte>(bytes, 1, 3);
			return value.SequenceEqual(mem.Span) && mem.Span.StartsWith(value.Slice(0, 2)) && value.EndsWith(mem.Span.Slice(2)) && !mem.Span.EndsWith(value.Slice(0, 1));
			""" );
	}

	/// <summary>
	/// Array memory views share storage and respect the requested bounds.
	/// </summary>
	[TestMethod]
	public void ScriptsBorrowArrayMemory()
	{
		Check( """
			var bytes = new byte[] { 1, 2, 3 };
			var slice = bytes.AsMemory(1, 1);
			bytes[1] = (byte)9;
			return bytes.AsMemory().Length == 3 && bytes.AsMemory(3).IsEmpty && slice.ToArray()[0] == 9;
			""" );
	}

	/// <summary>
	/// Asynchronous writes and reads use the supplied slices, and a canceled read preserves position.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsTransferMemoryAsynchronously()
	{
		using var stream = new System.IO.MemoryStream();
		var write = Game.Scripting.CreateScript( "return stream.WriteAsync(source, token).AsTask();" );
		var read = Game.Scripting.CreateScript( "return stream.ReadAsync(dest, token).AsTask();" );
		var source = new System.ReadOnlyMemory<byte>( new byte[] { 7, 1, 2, 7 }, 1, 2 );
		var token = System.Threading.CancellationToken.None;
		var writing = write.With( "stream", stream ).With( "source", source ).With( "token", token ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( writing, write.LastError?.Message );
		await writing;

		byte[] bytes = [9, 9, 9, 9];
		var dest = new System.Memory<byte>( bytes, 1, 2 );
		stream.Position = 0;
		var canceled = read.With( "stream", stream ).With( "dest", dest ).With( "token", new System.Threading.CancellationToken( true ) )
			.RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNotNull( canceled, read.LastError?.Message );
		Assert.IsTrue( canceled.IsCanceled );
		Assert.AreEqual( 0L, stream.Position );

		var reading = read.With( "stream", stream ).With( "dest", dest ).With( "token", token ).RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNotNull( reading, read.LastError?.Message );
		Assert.AreEqual( 2, await reading );
		CollectionAssert.AreEqual( new byte[] { 9, 1, 2, 9 }, bytes );
	}

	/// <summary>
	/// Decoding reports the number of bytes written and rejects invalid or oversized input.
	/// </summary>
	[TestMethod]
	public void ScriptsDecodeBase64IntoBorrowedStorage()
	{
		Check( """
			var bytes = new byte[] { 9, 9, 9, 9 };
			var ok = System.Convert.TryFromBase64String("AQI=",bytes.AsSpan(1,2),out var count);
			var bad = System.Convert.TryFromBase64String("%%%%",bytes.AsSpan(1,2),out var invalid);
			var small = System.Convert.TryFromBase64String("AQI=",bytes.AsSpan(1,1),out var shortCount);
			return ok && count == 2 && !bad && invalid == 0 && !small && shortCount == 0 && bytes[0] == 9 && bytes[1] == 1 && bytes[2] == 2 && bytes[3] == 9;
			""" );
	}
}
