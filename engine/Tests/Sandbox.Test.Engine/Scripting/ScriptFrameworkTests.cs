using Sandbox.Engine;

namespace ScriptingTests;

/// <summary>
/// Exercises the explicitly granted framework APIs through the game scripting host.
/// </summary>
[TestClass, DoNotParallelize]
public partial class ScriptFrameworkTests
{
	private GlobalContext previous;
	private GlobalContext previousGame;

	/// <summary>
	/// Creates a game context with the usual scripting catalog.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		previous = GlobalContext.Current;
		previousGame = GlobalContext.Game;
		GlobalContext.Current = GlobalContext.Game = new GlobalContext { TypeLibrary = SharedTypeLibrary.ScriptingWithSystem };
	}

	/// <summary>
	/// Restores the context that was active before the script ran.
	/// </summary>
	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current.Shutdown();
		GlobalContext.Current = previous;
		GlobalContext.Game = previousGame;
	}

	/// <summary>
	/// Exercises stream operations.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseStreams()
	{
		Check( """
			var s = new System.IO.MemoryStream();
			s.WriteByte((byte)42);
			s.Seek(0L, System.IO.SeekOrigin.Begin);
			return s.ReadByte() == 42 && s.ToArray().Length == 1;
			""" );
	}

	/// <summary>
	/// Exercises text encodings.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseEncodings()
	{
		Check( """
			var e = System.Text.Encoding.UTF8;
			return e.GetString(e.GetBytes("café")) == "café";
			""" );
	}

	/// <summary>
	/// Exercises streaming ZIP archives.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseZipArchives()
	{
		Check( """
			var s = new System.IO.MemoryStream();
			var z = new System.IO.Compression.ZipArchive(s, System.IO.Compression.ZipArchiveMode.Create, true);
			var w = z.CreateEntry("a").Open();
			w.WriteByte((byte)37);
			w.Dispose();
			z.Dispose();
			s.Position = 0L;
			var r = new System.IO.Compression.ZipArchive(s);
			return r.GetEntry("a").Open().ReadByte() == 37;
			""" );
	}

	/// <summary>
	/// Exercises typed JSON serialization.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseJsonSerialization()
	{
		Check( """
			var o = new System.Text.Json.JsonSerializerOptions();
			o.WriteIndented = true;
			var s = System.Text.Json.JsonSerializer.Serialize<int>(42, o);
			return System.Text.Json.JsonSerializer.Deserialize<int>(s, o) == 42;
			""" );
	}

	/// <summary>
	/// Exercises binary number conversions.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseBitConversions()
	{
		Check( """
			var b = System.BitConverter.GetBytes(123456);
			return System.BitConverter.ToInt32(b, 0) == 123456;
			""" );
	}

	/// <summary>
	/// Exercises path manipulation.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUsePaths()
	{
		Check( """
			var p = System.IO.Path.Combine("maps", "demo.map");
			return System.IO.Path.GetFileNameWithoutExtension(p) == "demo" && System.IO.Path.GetExtension(p) == ".map";
			""" );
	}

	/// <summary>
	/// Exercises safe binary readers and writers.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseBinaryStreams()
	{
		Check( """
			var s = new System.IO.MemoryStream();
			var w = new System.IO.BinaryWriter(s);
			w.Write(73);
			w.Flush();
			s.Position = 0L;
			var r = new System.IO.BinaryReader(s);
			return r.ReadInt32() == 73;
			""" );
	}

	/// <summary>
	/// Exercises string comparers.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseStringComparers()
	{
		Check( """
			return System.StringComparer.OrdinalIgnoreCase.Compare("DOG", "dog") == 0 && System.StringComparer.Ordinal.Compare("DOG", "dog") != 0;
			""" );
	}

	/// <summary>
	/// Exercises Base64 and hex conversions.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseBaseConversions()
	{
		Check( """
			var bytes = System.Convert.FromHexString("CAFE");
			return System.Convert.ToHexString(System.Convert.FromBase64String(System.Convert.ToBase64String(bytes))) == "CAFE";
			""" );
	}

	/// <summary>
	/// Exercises JSON document traversal.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseJsonDocuments()
	{
		Check( """
			var d = System.Text.Json.JsonDocument.Parse("[42]");
			var root = d.RootElement;
			return root.ValueKind == System.Text.Json.JsonValueKind.Array && root[0].GetInt32() == 42;
			""" );
	}

	/// <summary>
	/// Exercises queues and stacks.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseQueuesAndStacks()
	{
		Check( """
			var q = new System.Collections.Generic.Queue<int>();
			q.Enqueue(2);
			q.Enqueue(3);
			var s = new System.Collections.Generic.Stack<int>();
			s.Push(q.Dequeue());
			s.Push(q.Dequeue());
			return s.Pop() == 3 && s.Peek() == 2 && q.Count == 0;
			""" );
	}

	/// <summary>
	/// Exercises common array operations.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseArrays()
	{
		Check( """
			var a = new int[3];
			System.Array.Fill<int>(a, 4);
			a[0] = 7;
			System.Array.Sort<int>(a);
			return System.Array.IndexOf<int>(a, 7) == 2;
			""" );
	}

	/// <summary>
	/// Exercises HTTP responses and content.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseHttpMessages()
	{
		Check( """
			var r = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Created);
			r.Content = new System.Net.Http.StringContent("created");
			r.Headers.Add("X-Game", "demo");
			return r.IsSuccessStatusCode && r.Headers.Contains("X-Game") && r.Content.Headers.ContentLength == 7;
			""" );
	}

	/// <summary>
	/// Exercises TimeSpan operations.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseDurations()
	{
		Check( """
			var t = System.TimeSpan.FromSeconds(90.0);
			return t.Minutes == 1 && t.Seconds == 30 && t.TotalSeconds == 90.0;
			""" );
	}

	/// <summary>
	/// Exercises invariant culture formatting.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseCultures()
	{
		Check( """
			var c = System.Globalization.CultureInfo.InvariantCulture;
			var t = System.TimeSpan.Parse("00:00:03", c);
			return t.Seconds == 3 && (1.5).ToString("F2", c) == "1.50";
			""" );
	}

	/// <summary>
	/// Exercises safe stream text readers.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseTextReaders()
	{
		Check( """
			var s = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("one\ntwo"));
			var r = new System.IO.StreamReader(s);
			return r.ReadLine() == "one" && r.ReadToEnd() == "two";
			""" );
	}

	/// <summary>
	/// Exercises gzip and deflate streams.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseCompressionStreams()
	{
		Check( """
			var s = new System.IO.MemoryStream();
			var w = new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionLevel.Fastest, true);
			w.WriteByte((byte)19);
			w.Dispose();
			s.Position = 0L;
			var r = new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress);
			return r.ReadByte() == 19;
			""" );
	}

	/// <summary>
	/// Exercises regular expressions and captures.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseRegularExpressions()
	{
		Check( """
			var r = new System.Text.RegularExpressions.Regex("a(b+)");
			var m = r.Match("abb");
			return m.Groups[1].Value == "bb" && r.Replace("abb", "x") == "x";
			""" );
	}

	/// <summary>
	/// Exercises SHA256 byte array hashing.
	/// </summary>
	[TestMethod]
	public void ScriptsCanUseHashes()
	{
		Check( """
			var bytes = System.Text.Encoding.UTF8.GetBytes("abc");
			return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) == "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
			""" );
	}

	private static void Check( string source )
	{
		var script = Game.Scripting.CreateScript( source );
		var result = script.RunAndReturn<bool>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.IsTrue( result, source );
	}

	/// <summary>
	/// Checks that neighboring APIs and overloads require their own grant.
	/// </summary>
	[TestMethod]
	[DataRow( "return new System.IO.MemoryStream().GetBuffer();" )]
	[DataRow( "return System.Text.Encoding.UTF8.GetDecoder();" )]
	[DataRow( "return System.IO.Compression.ZipFile.OpenRead(\"a.zip\");" )]
	[DataRow( "return new System.Text.Json.JsonSerializerOptions().TypeInfoResolver;" )]
	[DataRow( "return System.IO.Path.GetFullPath(\"demo\");" )]
	[DataRow( "return new System.IO.BinaryReader(new System.IO.MemoryStream()).ReadHalf();" )]
	[DataRow( "return System.Convert.ChangeType(\"1\", null);" )]
	[DataRow( "return new System.Net.Http.HttpClient();" )]
	[DataRow( "System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;" )]
	[DataRow( "return new System.IO.StreamReader(\"file.txt\");" )]
	[DataRow( "return System.Security.Cryptography.SHA256.Create();" )]
	[DataRow( "return System.Enum.GetUnderlyingType(typeof(System.IO.SeekOrigin));" )]
	[DataRow( "return System.Collections.Generic.CollectionExtensions.AsReadOnly(new Dictionary<string,int>());" )]
	[DataRow( "return System.Text.Json.JsonSerializer.Deserialize(\"42\", typeof(int));" )]
	[DataRow( "return System.Buffers.Binary.BinaryPrimitives.ReadHalfBigEndian(new byte[2]);" )]
	[DataRow( "return new System.Net.Http.StringContent(\"[]\").ReadFromJsonAsAsyncEnumerable<int>();" )]
	[DataRow( "return new System.ArgumentException().TargetSite;" )]
	[DataRow( "return new System.Memory<int>(new int[4]);" )]
	[DataRow( "return new System.ArraySegment<int>(new int[2]);" )]
	[DataRow( "var w = new System.Text.Json.Utf8JsonWriter(new System.IO.MemoryStream()); w.WriteRawValue(\"{}\", true);" )]
	[DataRow( "return new int[1].AsSpan().Length;" )]
	[DataRow( "new System.Threading.Tasks.TaskCompletionSource<int>().SetResult(3);" )]
	[DataRow( "var input = new System.ReadOnlyMemory<byte>(new byte[1]); input.Span.Clear();" )]
	[DataRow( "new System.Threading.SemaphoreSlim(1).Wait();" )]
	[DataRow( "System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;" )]
	[DataRow( "return new int[2].AsMemory().Length;" )]
	[DataRow( "new System.Threading.Tasks.TaskCompletionSource().SetResult();" )]
	[DataRow( "return System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals;" )]
	public void ScriptsRequireAnExplicitGrant( string source )
	{
		var script = Game.Scripting.CreateScript( source );
		Assert.IsFalse( script.Run(), source );
		Assert.IsNotNull( script.LastError );
	}

	/// <summary>
	/// Matches the C# compiler redirect for stream-backed reader and compression constructors.
	/// </summary>
	[TestMethod]
	[DataRow( "new System.IO.BinaryReader(new System.IO.MemoryStream())", typeof( Sandbox.Internal.SafeBinaryReader ) )]
	[DataRow( "new System.IO.StreamReader(new System.IO.MemoryStream())", typeof( Sandbox.Internal.SafeStreamReader ) )]
	[DataRow( "new System.IO.Compression.GZipStream(new System.IO.MemoryStream(), System.IO.Compression.CompressionLevel.Fastest)", typeof( Sandbox.Internal.SafeGZipStream ) )]
	[DataRow( "new System.IO.Compression.DeflateStream(new System.IO.MemoryStream(), System.IO.Compression.CompressionMode.Decompress)", typeof( Sandbox.Internal.SafeDeflateStream ) )]
	[DataRow( "new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(), System.IO.Compression.ZipArchiveMode.Create)", typeof( Sandbox.Internal.SafeZipArchive ) )]
	[DataRow( "new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(), System.IO.Compression.ZipArchiveMode.Create).CreateEntry(\"a\").Open()", typeof( Sandbox.Internal.EntryStream ) )]
	public void ScriptsConstructSafeReaders( string expression, System.Type expected )
	{
		var script = Game.Scripting.CreateScript( $"return {expression};" );
		using var reader = script.RunAndReturn<System.IDisposable>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.AreEqual( expected, reader.GetType() );
	}
}
