using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace JsonTests;

/// <summary>
/// A blob that hashes its data, counting how often it's serialized. Its value is edited in place, nothing is told.
/// </summary>
public class HashingBlob : BlobData
{
	public static int Serializes;

	public int Value { get; set; }

	private protected override bool HashesContent => true;

	private protected override ulong HashContent() => (ulong)Value * 0x9E3779B97F4A7C15UL + 1;

	public override void Serialize( ref Writer writer )
	{
		Serializes++;
		writer.Stream.Write( Value );
	}

	public override void Deserialize( ref Reader reader ) => Value = reader.Stream.Read<int>();
}

[TestClass]
[DoNotParallelize]
public class BlobKeptDataTest
{
	/// <summary>
	/// A map's blob, loaded from the mounted file and still unchanged, goes into a join snapshot by the file's id without
	/// being serialized again. Edited in place, it's serialized and sent.
	/// </summary>
	[TestMethod]
	public void JoinSnapshotReusesUnchangedLoadedBlob()
	{
		var context = Sandbox.Engine.GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		context.FileMount = files;

		try
		{
			JsonNode mapNode;
			using ( var saved = BlobDataSerializer.Capture() )
			{
				mapNode = Json.ToNode( new HashingBlob { Value = 10 } );
				files.WriteAllBytes( "/maps/test.scene_d", saved.ToByteArray() );
			}

			HashingBlob loaded;
			using ( BlobDataSerializer.LoadFrom( "maps/test.scene_c" ) )
				loaded = Json.FromNode( mapNode, typeof( HashingBlob ) ) as HashingBlob;

			Assert.AreEqual( 10, loaded?.Value );

			// Unchanged: referenced by the file's id, not serialized
			HashingBlob.Serializes = 0;
			JsonNode node;
			List<string> sources;
			int sent;
			using ( var capture = BlobDataSerializer.Capture( referenceMounted: true ) )
			{
				node = Json.ToNode( loaded );
				sources = capture.Sources;
				sent = capture.Detach().Length;
			}

			Assert.AreEqual( 0, HashingBlob.Serializes, "An unchanged blob was serialized again" );
			Assert.AreEqual( mapNode["$blob"]?.ToString(), node["$blob"]?.ToString() );
			CollectionAssert.AreEqual( new[] { "maps/test.scene" }, sources );
			Assert.AreEqual( 0, sent );

			// Edited in place: serialized and sent, and read back as the new value
			loaded.Value = 11;
			byte[] wire;
			using ( var capture = BlobDataSerializer.Capture( referenceMounted: true ) )
			{
				node = Json.ToNode( loaded );
				wire = capture.ToByteArray();
				sent = capture.Detach().Length;
			}

			Assert.AreEqual( 1, HashingBlob.Serializes );
			Assert.AreEqual( 1, sent );

			using ( BlobDataSerializer.LoadFromMemory( wire ) )
				Assert.AreEqual( 11, (Json.FromNode( node, typeof( HashingBlob ) ) as HashingBlob)?.Value );
		}
		finally
		{
			context.FileMount = previous;
		}
	}

	/// <summary>
	/// Saves take the kept bytes too while the data is unchanged, and serialize again once it isn't.
	/// </summary>
	[TestMethod]
	public void SavesReuseUnchangedBytes()
	{
		var blob = new HashingBlob { Value = 1 };

		using ( BlobDataSerializer.Capture() ) Json.ToNode( blob );

		HashingBlob.Serializes = 0;
		byte[] saved;
		JsonNode node;
		using ( var capture = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( blob );
			saved = capture.ToByteArray();
		}

		Assert.AreEqual( 0, HashingBlob.Serializes );

		using ( BlobDataSerializer.LoadFromMemory( saved ) )
			Assert.AreEqual( 1, (Json.FromNode( node, typeof( HashingBlob ) ) as HashingBlob)?.Value );

		blob.Value = 2;
		using ( BlobDataSerializer.Capture() ) Json.ToNode( blob );
		Assert.AreEqual( 1, HashingBlob.Serializes );
	}

	/// <summary>
	/// A blob made at runtime is serialized for its first join snapshot, then reused until its data changes.
	/// </summary>
	[TestMethod]
	public void RuntimeBlobSerializesOncePerChange()
	{
		var blob = new HashingBlob { Value = 5 };

		HashingBlob.Serializes = 0;
		JsonNode first, second;
		using ( BlobDataSerializer.Capture( referenceMounted: true ) ) first = Json.ToNode( blob );
		using ( BlobDataSerializer.Capture( referenceMounted: true ) ) second = Json.ToNode( blob );

		Assert.AreEqual( 1, HashingBlob.Serializes );
		Assert.AreEqual( first["$blob"]?.ToString(), second["$blob"]?.ToString() );

		blob.Value = 6;
		byte[] wire;
		JsonNode third;
		using ( var capture = BlobDataSerializer.Capture( referenceMounted: true ) )
		{
			third = Json.ToNode( blob );
			wire = capture.ToByteArray();
		}

		Assert.AreEqual( 2, HashingBlob.Serializes );

		using ( BlobDataSerializer.LoadFromMemory( wire ) )
			Assert.AreEqual( 6, (Json.FromNode( third, typeof( HashingBlob ) ) as HashingBlob)?.Value );
	}
}
