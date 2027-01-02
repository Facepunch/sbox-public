using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;

namespace JsonTests;

/// <summary>
/// Test blob for binary serialization testing
/// </summary>
public class TestBlob : BlobData
{
	public int IntValue { get; set; }
	public string StringValue { get; set; }
	public List<Vector3> Positions { get; set; } = new();

	public override int Version => 1;

	public override void Serialize( ref Writer writer )
	{
		writer.Stream.Write( IntValue );
		writer.Stream.Write( StringValue ?? "" );
		writer.Stream.Write( Positions.Count );
		foreach ( var pos in Positions )
		{
			writer.Stream.Write( pos );
		}
	}

	public override void Deserialize( ref Reader reader )
	{
		IntValue = reader.Stream.Read<int>();
		StringValue = reader.Stream.Read<string>();
		int count = reader.Stream.Read<int>();
		Positions = new List<Vector3>( count );
		for ( int i = 0; i < count; i++ )
		{
			Positions.Add( reader.Stream.Read<Vector3>() );
		}
	}
}

[TestClass]
[DoNotParallelize]
public class BlobSerializationTest
{
	[TestMethod]
	public void DetachedBlobPackingKeepsCapturedData()
	{
		var blob = new TestBlob { IntValue = 42, StringValue = "Captured" };
		byte[] expected;
		BlobDataSerializer.CapturedBlob[] detached;
		using ( var context = BlobDataSerializer.Capture() )
		{
			BlobDataSerializer.RegisterBlob( blob, out _ );
			expected = context.ToByteArray();
			detached = context.Detach();
		}
		blob.IntValue = 99;
		var actual = System.Threading.Tasks.Task.Run( () => BlobDataSerializer.PackBlobs( detached ) ).GetAwaiter().GetResult();
		CollectionAssert.AreEqual( expected, actual );
	}

	/// <summary>JSON written with nothing to hold its blobs has their data in it, and can be put in a data file and back.</summary>
	[TestMethod]
	public void BlobsWithoutAContextAreInTheJson()
	{
		var written = new ContainerWithBlob { Name = "a", BlobData = new TestBlob { IntValue = 42, StringValue = "Hello", Positions = [new Vector3( 1, 2, 3 )] } };

		static void Check( JsonNode json )
		{
			var read = Json.FromNode<ContainerWithBlob>( json );
			Assert.AreEqual( 42, read.BlobData.IntValue );
			Assert.AreEqual( "Hello", read.BlobData.StringValue );
			Assert.AreEqual( new Vector3( 1, 2, 3 ), read.BlobData.Positions.Single() );
		}

		var inline = Json.ToNode( written );
		Check( inline );

		// The same data has the same id either way
		using ( BlobDataSerializer.Capture() )
			Assert.AreEqual( (string)Json.ToNode( written )["BlobData"]["$blob"], (string)inline["BlobData"]["$blob"] );

		// In an ambient context the data still comes from the json
		using ( BlobDataSerializer.LoadFromMemory( [] ) )
			Check( inline );

		var json = inline.DeepClone();
		byte[] data;
		using ( var capture = BlobDataSerializer.Capture() )
		{
			Assert.IsTrue( BlobDataSerializer.CaptureInline( json ) );
			Assert.IsFalse( BlobDataSerializer.CaptureInline( json ), "there's none left" );
			data = capture.ToByteArray();
			Check( json );
		}

		Assert.IsNull( json["BlobData"]["$data"] );
		Assert.IsNull( Json.FromNode<ContainerWithBlob>( json ).BlobData );

		using ( BlobDataSerializer.LoadFromMemory( data ) )
		{
			Check( json );
			BlobDataSerializer.MakeInline( json );
		}

		Check( json );
		Assert.IsTrue( JsonNode.DeepEquals( inline, json ), "a prefab's instances are compared with it by their json" );
	}

	/// <summary>The same data can be in some JSON twice, and one of them be damaged. The other is what's saved, whichever comes first.</summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1 )]
	public void GoodCopyInTheJsonIsUsed( int damaged )
	{
		JsonNode[] copies = [Json.ToNode( new TestBlob { IntValue = 42 } ), Json.ToNode( new TestBlob { IntValue = 42 } )];
		var id = Guid.Parse( (string)copies[0]["$blob"] );
		var good = copies[0]["$data"][0].GetValue<string>();
		var bytes = Convert.FromBase64String( good );
		bytes[^1]++;
		copies[damaged]["$data"][0] = Convert.ToBase64String( bytes );
		bytes[^1]--;

		using var capture = BlobDataSerializer.Capture();
		Assert.IsTrue( BlobDataSerializer.CaptureInline( new JsonArray( copies ) ) );
		CollectionAssert.AreEqual( bytes, capture.Blobs[id].Data );
	}

	/// <summary>So it is when something that was kept is put back beside a copy that's there already.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void GoodCopyIsAttached( bool damaged )
	{
		byte[] good = [1, 0, 0, 0, 7], wrong = [1, 0, 0, 0, 8];
		var id = BlobDataSerializer.DeriveContentGuid( good );
		using var capture = BlobDataSerializer.Capture();
		capture.Blobs[id] = new( null, damaged ? wrong : good );
		BlobDataSerializer.Attach( new() { ["$blob"] = id.ToString() }, new() { [id] = damaged ? good : wrong } );
		CollectionAssert.AreEqual( good, capture.Blobs[id].Data );
	}

	/// <summary>A json string can't be as long as the biggest terrains' maps, so theirs are in pieces.</summary>
	[TestMethod]
	public void BigBlobsAreInTheJsonInPieces()
	{
		var bytes = new byte[130 << 20];
		new Random( 1 ).NextBytes( bytes.AsSpan( 100 << 20 ) );
		var json = Json.ToNode( new BytesBlob { Bytes = bytes } );
		Assert.AreEqual( 3, json["$data"].AsArray().Count );
		Assert.IsTrue( Json.FromNode<BytesBlob>( json ).Bytes.AsSpan().SequenceEqual( bytes ) );

		using var capture = BlobDataSerializer.Capture();
		BlobDataSerializer.CaptureInline( json );
		BlobDataSerializer.MakeInline( json );
		Assert.AreEqual( 3, json["$data"].AsArray().Count );
		Assert.IsTrue( Json.FromNode<BytesBlob>( json ).Bytes.AsSpan().SequenceEqual( bytes ) );
	}

	public class BytesBlob : BlobData
	{
		public byte[] Bytes;

		public override void Serialize( ref Writer writer )
		{
			writer.Stream.Write( Bytes.Length );
			writer.Stream.Write( Bytes );
		}

		public override void Deserialize( ref Reader reader )
		{
			Bytes = new byte[reader.Stream.Read<int>()];
			reader.Stream.Read( Bytes, 0, Bytes.Length );
		}
	}

	[TestMethod]
	public void BlobSerializeToNode()
	{
		var blob = new TestBlob
		{
			IntValue = 42,
			StringValue = "Hello Blob",
			Positions = new List<Vector3>
			{
				new Vector3( 1, 2, 3 ),
				new Vector3( 4, 5, 6 )
			}
		};

		var testFilePath = Path.GetTempFileName();

		using var blobs = BlobDataSerializer.Capture();
		var node = Json.ToNode( blob );

		Assert.IsNotNull( node );
		Assert.IsInstanceOfType( node, typeof( JsonObject ) );

		var obj = node as JsonObject;
		Assert.IsTrue( obj.ContainsKey( "$blob" ) );
		Assert.IsTrue( Guid.TryParse( obj["$blob"].ToString(), out _ ) );

		SourceData.Write( testFilePath, node.ToJsonString(), blobs.ToByteArray() );
		Assert.AreEqual( 1, SourceData.Files( testFilePath ).Count() );

		File.Delete( testFilePath );
		SourceData.Delete( testFilePath );
	}

	[TestMethod]
	public void BlobRoundTrip()
	{
		// Arrange
		var originalBlob = new TestBlob
		{
			IntValue = 123,
			StringValue = "Test Data",
			Positions = new List<Vector3>
			{
				new Vector3( 10, 20, 30 ),
				new Vector3( 40, 50, 60 )
			}
		};

		var testFilePath = Path.GetTempFileName();

		JsonNode node;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( originalBlob );
			SourceData.Write( testFilePath, node.ToJsonString(), blobs.ToByteArray() );
		}

		TestBlob deserializedBlob;
		using ( var blobs = BlobDataSerializer.LoadFrom( testFilePath ) )
		{
			deserializedBlob = Json.FromNode( node, typeof( TestBlob ) ) as TestBlob;
		}

		Assert.IsNotNull( deserializedBlob );
		Assert.AreEqual( originalBlob.IntValue, deserializedBlob.IntValue );
		Assert.AreEqual( originalBlob.StringValue, deserializedBlob.StringValue );
		Assert.AreEqual( originalBlob.Positions.Count, deserializedBlob.Positions.Count );

		for ( int i = 0; i < originalBlob.Positions.Count; i++ )
		{
			Assert.AreEqual( originalBlob.Positions[i], deserializedBlob.Positions[i] );
		}

		File.Delete( testFilePath );
		SourceData.Delete( testFilePath );
	}

	[TestMethod]
	public void MultipleBlobs()
	{
		var blob1 = new TestBlob { IntValue = 100, StringValue = "Blob 1" };
		var blob2 = new TestBlob { IntValue = 200, StringValue = "Blob 2" };

		var testFilePath = Path.GetTempFileName();

		JsonNode node1, node2;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node1 = Json.ToNode( blob1 );
			node2 = Json.ToNode( blob2 );
			SourceData.Write( testFilePath, $"[{node1.ToJsonString()}, {node2.ToJsonString()}]", blobs.ToByteArray() );
		}

		TestBlob result1, result2;
		using ( var blobs = BlobDataSerializer.LoadFrom( testFilePath ) )
		{
			result1 = Json.FromNode( node1, typeof( TestBlob ) ) as TestBlob;
			result2 = Json.FromNode( node2, typeof( TestBlob ) ) as TestBlob;
		}

		Assert.IsNotNull( result1 );
		Assert.IsNotNull( result2 );
		Assert.AreEqual( 100, result1.IntValue );
		Assert.AreEqual( 200, result2.IntValue );

		File.Delete( testFilePath );
		SourceData.Delete( testFilePath );
	}

	[TestMethod]
	public void BlobUpgrade()
	{
		var testFilePath = Path.GetTempFileName();
		var blobPath = testFilePath + "_d";

		var blobGuid = Guid.NewGuid();

		var blobStream = ByteStream.Create( 256 );
		blobStream.Write( 1 ); // data version
		blobStream.Write( 42 ); // IntValue
		blobStream.Write( "Old Format" ); // StringValue
		var blobData = blobStream.ToArray();
		blobStream.Dispose();

		var fileStream = ByteStream.Create( 512 );

		fileStream.Write( 1 ); // File version
		fileStream.Write( 1 ); // Entry count

		// Calculate offset: Header (8 bytes) + TOC entry (32 bytes)
		long dataOffset = 8 + 32;

		// Write TOC entry
		fileStream.Write( blobGuid.ToByteArray() );
		fileStream.Write( 1 ); // Data version = 1 (old version)
		fileStream.Write( dataOffset );
		fileStream.Write( blobData.Length );

		// Write the blob data
		fileStream.Write( blobData );

		File.WriteAllBytes( blobPath, fileStream.ToArray() );
		fileStream.Dispose();

		// should trigger upgrade
		UpgradeableTestBlob upgradedBlob;
		using ( var blobs = BlobDataSerializer.LoadFrom( testFilePath ) )
		{
			var node = new JsonObject { ["$blob"] = blobGuid.ToString() };
			upgradedBlob = Json.FromNode( node, typeof( UpgradeableTestBlob ) ) as UpgradeableTestBlob;
		}

		Assert.IsNotNull( upgradedBlob );
		Assert.AreEqual( 42, upgradedBlob.IntValue );
		Assert.AreEqual( "Old Format", upgradedBlob.StringValue );
		Assert.IsNotNull( upgradedBlob.Positions );
		Assert.AreEqual( 0, upgradedBlob.Positions.Count );
		Assert.IsTrue( upgradedBlob.WasUpgraded );

		File.Delete( testFilePath );
		File.Delete( blobPath );
	}

	[TestMethod]
	public void ObjectWithBlobProperty()
	{
		var container = new ContainerWithBlob
		{
			Name = "Test Container",
			RegularValue = 999,
			BlobData = new TestBlob
			{
				IntValue = 456,
				StringValue = "Data in blob",
				Positions = new List<Vector3>
				{
					new Vector3( 1, 1, 1 ),
					new Vector3( 2, 2, 2 ),
					new Vector3( 3, 3, 3 )
				}
			}
		};

		var testFilePath = Path.GetTempFileName();

		JsonNode jsonNode;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			jsonNode = Json.ToNode( container );
			var json = jsonNode.ToJsonString();

			Console.WriteLine( "Generated JSON:" );
			Console.WriteLine( json );

			Assert.IsNotNull( json );
			Assert.IsTrue( json.Contains( "$blob" ), "JSON should contain $blob reference" );
			Assert.IsFalse( json.Contains( "\"IntValue\"" ), "Blob contents should NOT be in JSON" );

			SourceData.Write( testFilePath, json, blobs.ToByteArray() );
			Assert.AreEqual( 1, SourceData.Files( testFilePath ).Count() );
		}

		ContainerWithBlob deserialized;
		using ( var blobs = BlobDataSerializer.LoadFrom( testFilePath ) )
		{
			deserialized = Json.FromNode( jsonNode, typeof( ContainerWithBlob ) ) as ContainerWithBlob;
		}

		Assert.IsNotNull( deserialized );
		Assert.AreEqual( "Test Container", deserialized.Name );
		Assert.AreEqual( 999, deserialized.RegularValue );
		Assert.IsNotNull( deserialized.BlobData );
		Assert.AreEqual( 456, deserialized.BlobData.IntValue );
		Assert.AreEqual( "Data in blob", deserialized.BlobData.StringValue );
		Assert.AreEqual( 3, deserialized.BlobData.Positions.Count );

		File.Delete( testFilePath );
		SourceData.Delete( testFilePath );
	}

	[TestMethod]
	public void InlineBlobRoundTrip()
	{
		var blob = new TestBlob
		{
			IntValue = 123,
			StringValue = "Inline Data",
			Positions = new List<Vector3>
			{
				new Vector3( 10, 20, 30 ),
				new Vector3( 40, 50, 60 )
			}
		};

		JsonNode node;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( blob );
			blobs.SaveTo( node );
		}

		Assert.IsNotNull( node["__blobdata"] );

		TestBlob result;
		using ( var blobs = BlobDataSerializer.LoadFrom( node ) )
		{
			result = Json.FromNode( node, typeof( TestBlob ) ) as TestBlob;
		}

		Assert.IsNotNull( result );
		Assert.AreEqual( blob.IntValue, result.IntValue );
		Assert.AreEqual( blob.StringValue, result.StringValue );
		Assert.IsTrue( blob.Positions.SequenceEqual( result.Positions ) );
	}

	[TestMethod]
	public void InlineBlobProperty()
	{
		var container = new ContainerWithBlob
		{
			Name = "Inline Container",
			RegularValue = 777,
			BlobData = new TestBlob { IntValue = 456, StringValue = "Data in blob" }
		};

		JsonNode node;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node = Json.ToNode( container );
			blobs.SaveTo( node );
		}

		ContainerWithBlob result;
		using ( var blobs = BlobDataSerializer.LoadFrom( node ) )
		{
			result = Json.FromNode( node, typeof( ContainerWithBlob ) ) as ContainerWithBlob;
		}

		Assert.IsNotNull( result );
		Assert.AreEqual( "Inline Container", result.Name );
		Assert.AreEqual( 777, result.RegularValue );
		Assert.IsNotNull( result.BlobData );
		Assert.AreEqual( 456, result.BlobData.IntValue );
		Assert.AreEqual( "Data in blob", result.BlobData.StringValue );
	}

	[TestMethod]
	public void SaveToNodeWithNoBlobs()
	{
		var node = new JsonObject { ["Name"] = "Nothing here" };

		using ( var blobs = BlobDataSerializer.Capture() )
		{
			Assert.IsFalse( blobs.SaveTo( node ) );
		}

		Assert.IsFalse( node.ContainsKey( "__blobdata" ) );
	}

	[TestMethod]
	public void LoadFromNodeWithNoBlobs()
	{
		var node = new JsonObject { ["$blob"] = Guid.NewGuid().ToString() };

		TestBlob result;
		using ( var blobs = BlobDataSerializer.LoadFrom( node ) )
		{
			result = Json.FromNode( node, typeof( TestBlob ) ) as TestBlob;
		}

		Assert.IsNull( result );
	}

	[TestMethod]
	public void ContextLoadFromMergesSeparatelyCapturedBlobs()
	{
		var blob1 = new TestBlob { IntValue = 1, StringValue = "First" };
		var blob2 = new TestBlob { IntValue = 2, StringValue = "Second" };

		// Capture each blob in its own context, like per-object undo snapshots do
		JsonNode node1, node2;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node1 = Json.ToNode( blob1 );
			blobs.SaveTo( node1 );
		}

		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node2 = Json.ToNode( blob2 );
			blobs.SaveTo( node2 );
		}

		// Merge both into one shared context - both must be readable
		using ( var blobs = BlobDataSerializer.LoadFromMemory( default ) )
		{
			blobs.LoadFrom( node1 );
			blobs.LoadFrom( node2 );

			var result1 = Json.FromNode( node1, typeof( TestBlob ) ) as TestBlob;
			var result2 = Json.FromNode( node2, typeof( TestBlob ) ) as TestBlob;

			Assert.AreEqual( "First", result1?.StringValue );
			Assert.AreEqual( "Second", result2?.StringValue );
		}
	}

	[TestMethod]
	public void ContextLoadFromToleratesMissingData()
	{
		using var blobs = BlobDataSerializer.LoadFromMemory( default );

		blobs.LoadFrom( null );
		blobs.LoadFrom( new JsonObject { ["Name"] = "no blob data here" } );
	}

	[TestMethod]
	public void UnchangedContentSerializesIdentically()
	{
		// Two separate instances with identical content, captured in separate contexts -
		// like re-saving an unchanged scene. Ids are derived from content, so the json
		// and the blob payload must come out byte-identical, or every save dirties the file.
		static TestBlob MakeBlob() => new()
		{
			IntValue = 42,
			StringValue = "Stable",
			Positions = new List<Vector3> { new Vector3( 1, 2, 3 ) }
		};

		JsonNode node1, node2;
		byte[] data1, data2;

		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node1 = Json.ToNode( MakeBlob() );
			data1 = blobs.ToByteArray();
		}

		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node2 = Json.ToNode( MakeBlob() );
			data2 = blobs.ToByteArray();
		}

		Assert.AreEqual( node1.ToJsonString(), node2.ToJsonString(), "Identical blob content must produce an identical $blob reference" );
		CollectionAssert.AreEqual( data1, data2, "Identical blob content must produce identical blob file bytes" );
	}

	[TestMethod]
	public void ChangedContentGetsNewBlobId()
	{
		JsonNode node1, node2;

		using ( var blobs = BlobDataSerializer.Capture() )
		{
			node1 = Json.ToNode( new TestBlob { IntValue = 1 } );
			node2 = Json.ToNode( new TestBlob { IntValue = 2 } );

			// both blobs must stay readable in the capture context
			Assert.AreEqual( 1, (Json.FromNode( node1, typeof( TestBlob ) ) as TestBlob)?.IntValue );
			Assert.AreEqual( 2, (Json.FromNode( node2, typeof( TestBlob ) ) as TestBlob)?.IntValue );
		}

		Assert.AreNotEqual( node1.ToJsonString(), node2.ToJsonString(), "Different blob content must produce different $blob references" );
	}

	[TestMethod]
	[DataRow( "/maps/test.scene_d" )]
	[DataRow( "/maps/test_scene_data/source/terrain/ground.bin" )]
	public void BlobCapture_BlobFromMountedFile_IsReferencedNotSent( string file )
	{
		// Arrange: a mounted scene holding one blob, loaded from that file
		var context = Sandbox.Engine.GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		context.FileMount = files;

		try
		{
			JsonNode mapNode;
			using ( var saved = BlobDataSerializer.Capture() )
			{
				mapNode = Json.ToNode( new TestBlob { IntValue = 10, StringValue = "FromMap" } );
				files.CreateDirectory( Path.GetDirectoryName( file ).Replace( '\\', '/' ) );
				files.WriteAllBytes( file, saved.ToByteArray() );
			}

			using ( BlobDataSerializer.LoadFrom( "maps/test.scene_c" ) )
			{
				Assert.IsNotNull( Json.FromNode( mapNode, typeof( TestBlob ) ) );
			}

			// Act: snapshot the unchanged map blob alongside one that only exists at runtime
			JsonNode unchangedNode, runtimeNode;
			byte[] wire;
			int sent;
			List<string> sources;
			using ( var capture = BlobDataSerializer.Capture( referenceMounted: true ) )
			{
				unchangedNode = Json.ToNode( new TestBlob { IntValue = 10, StringValue = "FromMap" } );
				runtimeNode = Json.ToNode( new TestBlob { IntValue = 99, StringValue = "Runtime" } );
				wire = capture.ToByteArray();
				sent = capture.Detach().Length;
				sources = capture.Sources;
			}

			// Assert: only the runtime blob is sent, and the receiver reads the other from its mount
			Assert.AreEqual( 1, sent );
			CollectionAssert.AreEqual( new[] { "maps/test.scene" }, sources );

			using ( BlobDataSerializer.LoadFromMemory( wire, sources ) )
			{
				var unchanged = Json.FromNode( unchangedNode, typeof( TestBlob ) ) as TestBlob;
				var runtime = Json.FromNode( runtimeNode, typeof( TestBlob ) ) as TestBlob;

				Assert.AreEqual( "FromMap", unchanged?.StringValue );
				Assert.AreEqual( "Runtime", runtime?.StringValue );
			}

			using ( BlobDataSerializer.LoadFromMemory( wire, ["C:/outside/test.scene"] ) )
			{
				Assert.IsNull( Json.FromNode( unchangedNode, typeof( TestBlob ) ), "A source that isn't mounted must not resolve" );
			}
		}
		finally
		{
			context.FileMount = previous;
		}
	}

	[TestMethod]
	public void BlobLoad_ReferencedBlobNotInMountedFile_WarnsOnce()
	{
		// Arrange: our copy of the file the sender named holds a different blob to theirs
		var context = Sandbox.Engine.GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		context.FileMount = files;

		var warnings = new List<string>();
		void OnLog( LogEvent entry )
		{
			if ( entry.Level == LogLevel.Warn && entry.Message.Contains( "mismatch.scene" ) ) warnings.Add( entry.Message );
		}

		var wasEnabled = Logging.Enabled;
		Logging.Enabled = true;
		Logging.OnEmitted += OnLog;

		try
		{
			JsonNode missingA, missingB;
			using ( BlobDataSerializer.Capture() )
			{
				missingA = Json.ToNode( new TestBlob { IntValue = 4, StringValue = "TheirsA" } );
				missingB = Json.ToNode( new TestBlob { IntValue = 5, StringValue = "TheirsB" } );
			}

			using ( var saved = BlobDataSerializer.Capture() )
			{
				Json.ToNode( new TestBlob { IntValue = 6, StringValue = "Ours" } );
				files.WriteAllBytes( "/maps/mismatch.scene_d", saved.ToByteArray() );
			}

			// Act: read blobs that were neither sent nor in the file, with and without a named file
			using ( BlobDataSerializer.LoadFromMemory( null ) )
			{
				Assert.IsNull( Json.FromNode( missingA, typeof( TestBlob ) ) );
			}

			Assert.AreEqual( 0, warnings.Count, "A context with no sources has nothing to report" );

			using ( BlobDataSerializer.LoadFromMemory( null, ["maps/mismatch.scene"] ) )
			{
				Assert.IsNull( Json.FromNode( missingA, typeof( TestBlob ) ) );
				Assert.IsNull( Json.FromNode( missingB, typeof( TestBlob ) ) );
			}

			// Assert: one warning for the load, naming the file
			Assert.AreEqual( 1, warnings.Count );
			StringAssert.Contains( warnings[0], "maps/mismatch.scene" );
		}
		finally
		{
			Logging.OnEmitted -= OnLog;
			Logging.Enabled = wasEnabled;
			context.FileMount = previous;
		}
	}
}

/// <summary>
/// Test blob that supports upgrading from version 1 to version 2
/// </summary>
public class UpgradeableTestBlob : BlobData
{
	public int IntValue { get; set; }
	public string StringValue { get; set; }
	public List<Vector3> Positions { get; set; } = new();
	public bool WasUpgraded { get; set; }

	public override int Version => 2;

	public override void Serialize( ref Writer writer )
	{
		writer.Stream.Write( IntValue );
		writer.Stream.Write( StringValue ?? "" );
		writer.Stream.Write( Positions.Count );
		foreach ( var pos in Positions )
		{
			writer.Stream.Write( pos );
		}
	}

	public override void Deserialize( ref Reader reader )
	{
		IntValue = reader.Stream.Read<int>();
		StringValue = reader.Stream.Read<string>();
		int count = reader.Stream.Read<int>();
		Positions = new List<Vector3>( count );
		for ( int i = 0; i < count; i++ )
		{
			Positions.Add( reader.Stream.Read<Vector3>() );
		}
	}

	public override void Upgrade( ref Reader reader, int fromVersion )
	{
		if ( fromVersion == 1 )
		{
			IntValue = reader.Stream.Read<int>();
			StringValue = reader.Stream.Read<string>();
			Positions = new List<Vector3>();
			WasUpgraded = true;
		}
		else
		{
			Deserialize( ref reader );
		}
	}
}

public class ContainerWithBlob
{
	public string Name { get; set; }
	public int RegularValue { get; set; }
	public TestBlob BlobData { get; set; }
}
