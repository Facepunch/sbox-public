using System;
using System.Buffers;
using System.IO;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// The System.Text.Json paths that would hand a package memory or a writer that trusted code reuses, checked without a
// race. A JsonDocument a package owns must not hold an array from ArrayPool<byte>.Shared: a read racing Dispose would
// read the array after trusted code rents it. A converter must not be handed a writer that trusted serialization later
// writes through. Loaded the way the engine loads a package.
[TestClass]
[DoNotParallelize]
public class JsonPoolOwnershipTest
{
	const string Source = """
		using System;
		using System.IO;
		using System.Text;
		using System.Text.Json;
		using System.Text.Json.Nodes;
		using System.Text.Json.Serialization;
		using System.Threading.Tasks;

		[JsonConverter( typeof( KeepWriter ) )]
		public class Box { }

		public class KeepWriter : JsonConverter<Box>
		{
			public static Utf8JsonWriter Kept;

			public override Box Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

			public override void Write( Utf8JsonWriter writer, Box value, JsonSerializerOptions options )
			{
				Kept = writer;
				writer.WriteNumberValue( 1 );
			}
		}

		public static class Documents
		{
			public static JsonDocument Parse( string json ) => JsonDocument.Parse( json );
			public static JsonDocument ParseStream( byte[] utf8 ) => JsonDocument.Parse( new MemoryStream( utf8 ) );
			public static JsonDocument ParseStreamAsync( byte[] utf8 ) => JsonDocument.ParseAsync( new MemoryStream( utf8 ) ).GetAwaiter().GetResult();
			public static JsonDocument Deserialize( string json ) => JsonSerializer.Deserialize<JsonDocument>( json );
			public static JsonDocument SerializeToDocument() => JsonSerializer.SerializeToDocument( new[] { 1, 2, 3 } );

			public static JsonDocument ParseValue( byte[] utf8 )
			{
				var reader = new Utf8JsonReader( utf8 );
				return JsonDocument.ParseValue( ref reader );
			}

			public static JsonDocument TryParseValue( byte[] utf8 )
			{
				var reader = new Utf8JsonReader( utf8 );
				return JsonDocument.TryParseValue( ref reader, out var document ) ? document : null;
			}
		}

		public static class Writers
		{
			public static void Serialize() => JsonSerializer.Serialize( new Box() );
			public static void SerializeToUtf8Bytes() => JsonSerializer.SerializeToUtf8Bytes( new Box() );
			public static void SerializeToElement() => JsonSerializer.SerializeToElement( new Box() );
			public static void SerializeToNode() => JsonSerializer.SerializeToNode( new Box() );
			public static void SerializeToDocument() => JsonSerializer.SerializeToDocument( new Box() ).Dispose();
			public static void SerializeToStream() => JsonSerializer.Serialize( new MemoryStream(), new Box() );
			public static void NodeToJsonString() => new JsonObject { ["box"] = JsonValue.Create( new Box() ) }.ToJsonString();

			public static void Inject()
			{
				try { KeepWriter.Kept.WriteStringValue( "PKG-INJECTED" ); }
				catch ( Exception ) { }
			}
		}
		""";

	static LoadContext context;
	static Type documents;
	static Type writers;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.jsonpoolownership", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		var assembly = context.LoadWithEmbeds( stream.ToArray() );
		documents = assembly.GetType( "Documents" );
		writers = assembly.GetType( "Writers" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	[TestMethod]
	public void Probe_PassesTheAccessCheck()
	{
		var result = CodeAccessGate.Verify( Source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, $"The probe must be legal package code: {result}" );
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( documents.Assembly ) ), "The package's context isn't sandboxed" );

		var json = typeof( JsonDocument ).Assembly;
		Console.WriteLine( $"System.Text.Json {json.Location}, module version id {json.ManifestModule.ModuleVersionId}" );
	}

	// 4090 bytes of UTF-8 make the document's text rent from the 4 KB bucket and its database from the 8 KB one
	static readonly string Json = "\"" + new string( 'a', 4088 ) + "\"";
	static byte[] Utf8 => System.Text.Encoding.UTF8.GetBytes( Json );

	[TestMethod]
	[DataRow( "Parse", 4096 )]
	[DataRow( "ParseStream", 4096 )]
	[DataRow( "ParseStreamAsync", 4096 )]
	[DataRow( "Deserialize", 4096 )]
	[DataRow( "ParseValue", 4096 )]
	[DataRow( "TryParseValue", 4096 )]
	[DataRow( "SerializeToDocument", 16384 )]
	public void PackageJsonDocument_HoldsNoArrayFromTheSharedPool( string method, int bucket )
	{
		var call = documents.GetMethod( method );
		object[] args = call.GetParameters().Length == 0 ? [] : call.GetParameters()[0].ParameterType == typeof( string ) ? [Json] : [Utf8];

		// ArrayPool<byte>.Shared gives a thread's next Rent of a size the array that thread returned last. Return one, let
		// the package make a document on this thread, and rent again: if the document took its memory from the shared
		// pool, it holds that array, and Rent gives a different one. A Gen2 GC can empty the slot too, so only a document
		// that holds the array every time fails.
		for ( var attempt = 0; attempt < 3; attempt++ )
		{
			var returned = ArrayPool<byte>.Shared.Rent( bucket );
			ArrayPool<byte>.Shared.Return( returned );

			using var document = (JsonDocument)call.Invoke( null, args );
			Assert.IsNotNull( document );

			var next = ArrayPool<byte>.Shared.Rent( bucket );
			ArrayPool<byte>.Shared.Return( next );

			if ( ReferenceEquals( returned, next ) )
				return;
		}

		Assert.Fail( $"JsonDocument from {method} holds an ArrayPool<byte>.Shared array that a package can read after Dispose returns it" );
	}

	sealed class Hook { }

	// Trusted code's converter: halfway through a trusted serialization, the package writes through the writer it kept
	sealed class HookConverter : JsonConverter<Hook>
	{
		public static Action OnWrite;

		public override Hook Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

		public override void Write( Utf8JsonWriter writer, Hook value, JsonSerializerOptions options )
		{
			OnWrite?.Invoke();
			writer.WriteStringValue( "hook" );
		}
	}

	sealed class Record
	{
		public string Before { get; set; } = "trusted-before";
		[JsonConverter( typeof( HookConverter ) )]
		public Hook Hook { get; set; } = new();
		public string After { get; set; } = "trusted-after";
	}

	[TestMethod]
	[DataRow( "Serialize" )]
	[DataRow( "SerializeToUtf8Bytes" )]
	[DataRow( "SerializeToElement" )]
	[DataRow( "SerializeToNode" )]
	[DataRow( "SerializeToDocument" )]
	[DataRow( "SerializeToStream" )]
	[DataRow( "NodeToJsonString" )]
	public void ConverterWriter_KeptByAPackage_NeverWritesIntoTrustedSerialization( string method )
	{
		// The package's converter keeps the writer it's given; then trusted code serializes on the same thread
		writers.GetMethod( method ).Invoke( null, null );

		var inject = writers.GetMethod( "Inject" );
		HookConverter.OnWrite = () => inject.Invoke( null, null );
		try
		{
			string json;
			try
			{
				json = JsonSerializer.Serialize( new Record() );
			}
			catch ( Exception e )
			{
				Assert.Fail( $"A package writing through the writer it kept from {method} broke trusted serialization: {e.GetType().Name}: {e.Message}" );
				return;
			}

			Assert.AreEqual( "{\"Before\":\"trusted-before\",\"Hook\":\"hook\",\"After\":\"trusted-after\"}", json, $"A package wrote into trusted serialization through the writer it kept from {method}" );
		}
		finally
		{
			HookConverter.OnWrite = null;
		}
	}
}
