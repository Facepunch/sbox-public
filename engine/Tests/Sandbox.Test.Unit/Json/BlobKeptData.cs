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

/// <summary>
/// The next version of <see cref="HashingBlob"/>, which keeps the first one's data as it is.
/// </summary>
public class NewerHashingBlob : HashingBlob
{
	public override int Version => 2;
	private protected override int OldestKeptVersion => 1;
	protected override bool LoadOnDemand => true;

	public bool Loaded => IsLoaded;

	/// <summary>Whether other threads could already change the value when it was hashed after loading.</summary>
	public bool? LoadedWhenHashed;

	private protected override ulong HashContent()
	{
		LoadedWhenHashed ??= IsLoaded;
		return base.HashContent();
	}

	public int LoadedValue { get { EnsureLoaded(); return Value; } }

	public override void Serialize( ref Writer writer )
	{
		EnsureLoaded();
		base.Serialize( ref writer );
	}
}

[TestClass]
[DoNotParallelize]
public class BlobKeptDataTest
{
	/// <summary>
	/// Data of a version a blob still keeps waits to be loaded, and copies and snapshots pass it on untouched. Only a file is written
	/// in the current version, whether or not it had loaded.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void OlderKeptDataIsUpgradedByWritingAFile( bool load )
	{
		JsonNode node;
		byte[] old;
		using ( var capture = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( new HashingBlob { Value = 7 } );
			old = capture.ToByteArray();
		}

		NewerHashingBlob Load( JsonNode from, byte[] data )
		{
			using ( BlobDataSerializer.LoadFromMemory( data ) )
				return Json.FromNode( from, typeof( NewerHashingBlob ) ) as NewerHashingBlob;
		}

		(JsonNode Node, byte[] Data) Write( NewerHashingBlob from, bool forFile )
		{
			using var capture = BlobDataSerializer.Capture( forFile: forFile );
			var written = Json.ToNode( from );
			return (written, capture.ToByteArray());
		}

		var blob = Load( node, old );
		Assert.IsFalse( blob.Loaded );
		if ( load ) Assert.AreEqual( 7, blob.LoadedValue );

		HashingBlob.Serializes = 0;
		var copy = Write( blob, forFile: false );
		CollectionAssert.AreEqual( old, copy.Data );
		Assert.AreEqual( 0, HashingBlob.Serializes );

		var file = Write( blob, forFile: true );
		Assert.AreNotEqual( node["$blob"].ToString(), file.Node["$blob"].ToString() );
		Assert.AreEqual( 1, HashingBlob.Serializes );
		Assert.AreEqual( 7, Load( file.Node, file.Data ).LoadedValue );

		// Written once, it's kept as the new version
		CollectionAssert.AreEqual( file.Data, Write( blob, forFile: true ).Data );
		Assert.AreEqual( 1, HashingBlob.Serializes );
	}

	/// <summary>
	/// Data is hashed before anything else can get at it. An edit from another thread would be in the hash of the stored bytes otherwise,
	/// and saves would keep writing those.
	/// </summary>
	[TestMethod]
	public void LoadedDataIsHashedBeforeItCanChange()
	{
		JsonNode node;
		byte[] data;
		using ( var capture = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( new NewerHashingBlob { Value = 3 } );
			data = capture.ToByteArray();
		}

		using var load = BlobDataSerializer.LoadFromMemory( data );
		var blob = Json.FromNode( node, typeof( NewerHashingBlob ) ) as NewerHashingBlob;
		Assert.AreEqual( 3, blob.LoadedValue );
		Assert.AreEqual( false, blob.LoadedWhenHashed );
	}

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
