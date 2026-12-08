namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Missing fields and unrepresentable numbers return false.
	/// </summary>
	[TestMethod]
	public void ScriptsReadOptionalJsonFields()
	{
		Check( """
			var root = System.Text.Json.JsonDocument.Parse("{\"score\":7,\"ratio\":1.5}").RootElement;
			if (root.TryGetProperty("missing", out var missing))
			{
			    return false;
			}
			if (!root.TryGetProperty("score", out var score))
			{
			    return false;
			}
			var ratio = root.GetProperty("ratio");
			var hasInt = score.TryGetInt32(out var n);
			var hasLong = score.TryGetInt64(out var l);
			var fractionalInt = ratio.TryGetInt32(out var whole);
			var hasDouble = ratio.TryGetDouble(out var d);
			return hasInt && n == 7 && hasLong && l == 7L && !fractionalInt && hasDouble && d == 1.5;
			""" );
	}

	/// <summary>
	/// Typed JSON can be written to a stream and read back from its new position.
	/// </summary>
	[TestMethod]
	public void ScriptsRoundTripJsonStreams()
	{
		Check( """
			var s = new System.IO.MemoryStream();
			System.Text.Json.JsonSerializer.Serialize<int>(s, 42);
			s.Position = 0L;
			return System.Text.Json.JsonSerializer.Deserialize<int>(s) == 42;
			""" );
	}

	/// <summary>
	/// An explicit JSON name takes precedence over the camel-case naming policy.
	/// </summary>
	[TestMethod]
	public void ScriptsControlJsonPropertyNames()
	{
		Check( """
			using System.Text.Json;
			using System.Text.Json.Serialization;
			public class ScoreRow
			{
			    [JsonPropertyName("points")]
			    public int HighScore { get; set; }
			    public int PlayerId { get; set; }
			}
			var options = new JsonSerializerOptions();
			options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
			var json = JsonSerializer.Serialize<ScoreRow>(new ScoreRow { HighScore = 8, PlayerId = 2 }, options);
			var root = JsonDocument.Parse(json).RootElement;
			return root.GetProperty("points").GetInt32() == 8 && root.GetProperty("playerId").GetInt32() == 2;
			""" );
	}

	/// <summary>
	/// The JSON contract includes fields and skips transient properties.
	/// </summary>
	[TestMethod]
	public void ScriptsControlJsonInclusion()
	{
		Check( """
			using System.Text.Json;
			using System.Text.Json.Serialization;
			public class SaveEntry
			{
			    [JsonRequired] public string Name { get; set; }
			    [JsonIgnore(Condition = JsonIgnoreCondition.Always)] public int Temp { get; set; }
			    [JsonInclude] public int Score;
			}
			var json = JsonSerializer.Serialize<SaveEntry>(new SaveEntry { Name = "red", Temp = 3, Score = 5 });
			JsonElement root = JsonDocument.Parse(json).RootElement;
			return !json.Contains("\"Temp\"") && root.GetProperty("Score").GetInt32() == 5 && root.GetProperty("Name").GetString() == "red";
			""" );
	}

	/// <summary>
	/// The selected enum converter writes names and reads them back into the enum type.
	/// </summary>
	[TestMethod]
	public void ScriptsRoundTripEnumNamesInJson()
	{
		Check( """
			using System.IO;
			using System.Text.Json;
			using System.Text.Json.Serialization;
			var options = new JsonSerializerOptions();
			options.Converters.Add(new JsonStringEnumConverter<FileMode>());
			var json = JsonSerializer.Serialize<FileMode>(FileMode.Append, options);
			return json == "\"Append\"" && JsonSerializer.Deserialize<FileMode>(json, options) == FileMode.Append;
			""" );
	}

	/// <summary>
	/// Nested values and escaped scalar strings survive an incremental UTF-8 round trip.
	/// </summary>
	[TestMethod]
	public void ScriptsWriteJsonIncrementally()
	{
		Check( """
			using System.Text.Json;
			var stream = new System.IO.MemoryStream();
			var writer = new Utf8JsonWriter(stream);
			writer.WriteStartObject();
			writer.WritePropertyName("events");
			writer.WriteStartArray();
			writer.WriteStringValue("a\"b");
			writer.WriteNumberValue(5);
			writer.WriteBooleanValue(true);
			writer.WriteNullValue();
			writer.WriteEndArray();
			writer.WriteEndObject();
			writer.Flush();
			writer.Dispose();
			var json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
			var events = JsonDocument.Parse(json).RootElement.GetProperty("events");
			return events.GetArrayLength() == 4 && events[0].GetString() == "a\"b" && events[1].GetInt32() == 5 && events[2].GetBoolean() && events[3].ValueKind == JsonValueKind.Null;
			""" );
	}

	/// <summary>
	/// Typed reads agree with their try forms and reject malformed identifiers.
	/// </summary>
	[TestMethod]
	public void ScriptsReadJsonIdentifiersAndTimestamps()
	{
		Check( """
			var root = System.Text.Json.JsonDocument.Parse("[\"00000000-0000-0000-0000-000000000001\",\"1970-01-01T00:00:02Z\",\"invalid\"]").RootElement;
			var id = root[0];
			var date = root[1];
			var bad = root[2];
			var okId = id.TryGetGuid(out var guid);
			var okTime = date.TryGetDateTimeOffset(out var offset);
			var okDate = date.TryGetDateTime(out var stamp);
			return okId && okTime && okDate && guid == id.GetGuid() && stamp == date.GetDateTime() && offset.ToUnixTimeSeconds() == 2L && date.GetDateTimeOffset().ToUnixTimeSeconds() == 2L && !bad.TryGetGuid(out var ignored);
			""" );
	}

	/// <summary>
	/// Deserializes a byte array and a borrowed subrange of that same input.
	/// </summary>
	[TestMethod]
	public void ScriptsDeserializeUtf8Buffers()
	{
		Check( """
			using System.Text.Json;
			var data = System.Text.Encoding.UTF8.GetBytes("[42]");
			var numbers = JsonSerializer.Deserialize<int[]>(data);
			var bytes = new System.ReadOnlyMemory<byte>(data, 1, 2);
			return numbers[0] == 42 && JsonSerializer.Deserialize<int>(bytes.Span) == 42;
			""" );
	}

	/// <summary>
	/// Scripts can opt into comments and trailing commas for a single serializer.
	/// </summary>
	[TestMethod]
	public void ScriptsReadJsonWithCommentsAndTrailingCommas()
	{
		Check( """
			var options = new System.Text.Json.JsonSerializerOptions();
			options.AllowTrailingCommas = true;
			options.ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip;
			var values = System.Text.Json.JsonSerializer.Deserialize<int[]>("/*comment*/[3,]", options);
			return values[0] == 3;
			""" );
	}

	/// <summary>
	/// Scripts serialize to the provided stream and read the same bytes asynchronously.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsRoundTripJsonStreamsAsynchronously()
	{
		using var stream = new System.IO.MemoryStream();
		var write = Game.Scripting.CreateScript( "return System.Text.Json.JsonSerializer.SerializeAsync<int>(stream, 37, null, token);" );
		var read = Game.Scripting.CreateScript( "return System.Text.Json.JsonSerializer.DeserializeAsync<int>(stream, null, token).AsTask();" );
		var token = System.Threading.CancellationToken.None;
		var writing = write.With( "stream", stream ).With( "token", token ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( writing, write.LastError?.Message );
		await writing;
		stream.Position = 0;
		var reading = read.With( "stream", stream ).With( "token", token ).RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNotNull( reading, read.LastError?.Message );
		Assert.AreEqual( 37, await reading );
	}

	/// <summary>
	/// Both JSON representations support a typed round trip without serializing the subtree to text.
	/// </summary>
	[TestMethod]
	public void ScriptsConvertJsonSubtrees()
	{
		Check( """
			using System.Text.Json;
			var values = new int[] { 11, 22 };
			var element = JsonSerializer.SerializeToElement<int[]>(values);
			var node = JsonSerializer.SerializeToNode<int[]>(values);
			return element[0].Deserialize<int>() == 11 && node[1].Deserialize<int>() == 22;
			""" );
	}

	/// <summary>
	/// Both document parsers honor the supplied options and leave the stream open.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsParseStreamDocuments()
	{
		using var stream = new System.IO.MemoryStream( "[7,]"u8.ToArray() );
		var options = new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true };
		var sync = Game.Scripting.CreateScript( "return System.Text.Json.JsonDocument.Parse(stream, options).RootElement[0].GetInt32();" );
		Assert.AreEqual( 7, sync.With( "stream", stream ).With( "options", options ).RunAndReturn<int>(), sync.LastError?.Message );

		stream.Position = 0;
		var read = Game.Scripting.CreateScript( "return System.Text.Json.JsonDocument.ParseAsync(stream, options, token);" );
		var task = read.With( "stream", stream ).With( "options", options ).With( "token", System.Threading.CancellationToken.None )
			.RunAndReturn<System.Threading.Tasks.Task<System.Text.Json.JsonDocument>>();
		Assert.IsNotNull( task, read.LastError?.Message );
		using var doc = await task;
		Assert.AreEqual( 7, doc.RootElement[0].GetInt32() );
		Assert.IsTrue( stream.CanRead );
	}

	/// <summary>
	/// Default ignore settings affect only serialization using those options.
	/// </summary>
	[TestMethod]
	public void ScriptsOmitDefaultJsonValues()
	{
		Check( """
			var options = new System.Text.Json.JsonSerializerOptions();
			options.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault;
			var item = new System.Collections.Generic.KeyValuePair<string,int>("score",0);
			var json = System.Text.Json.JsonSerializer.Serialize<System.Collections.Generic.KeyValuePair<string,int>>(item,options);
			return json == "{\"Key\":\"score\"}";
			""" );
	}

	/// <summary>
	/// Quoted numbers opt in independently for reading and writing.
	/// </summary>
	[TestMethod]
	public void ScriptsReadAndWriteQuotedJsonNumbers()
	{
		Check( """
			using System.Text.Json;
			using System.Text.Json.Serialization;
			var options = new JsonSerializerOptions();
			options.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString;
			var number = JsonSerializer.Deserialize<int>("\"42\"",options);
			return number == 42 && JsonSerializer.Serialize<int>(number,options) == "\"42\"";
			""" );
	}
}
