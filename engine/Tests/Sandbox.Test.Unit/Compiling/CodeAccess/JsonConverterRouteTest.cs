using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess
{
	// The runtime only takes System.Text.Json's cached writer out of reuse when a converter's code can come from a sandboxed
	// context. These are the indirect ways package code gets handed a writer: each keeps it, then trusted code serializes
	// on the same thread and the package writes through what it kept halfway through. Trusted output must not change.
	// The package references trusted types from this assembly the way a package references engine types.
	[TestClass]
	[DoNotParallelize]
	public class JsonConverterRouteTest
	{
		const string Source = """
			using System;
			using System.Collections.Generic;
			using System.Text.Json;
			using System.Text.Json.Serialization;
			using CompilingTests.CodeAccess.Trusted;

			public static class Kept
			{
				public static Utf8JsonWriter Writer;

				public static void Inject()
				{
					try { Writer?.WriteStringValue( "PKG-INJECTED" ); }
					catch ( Exception ) { }
				}
			}

			[JsonConverter( typeof( KeepWriter ) )]
			public class Box { }

			public class KeepWriter : JsonConverter<Box>
			{
				public override Box Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;
				public override void Write( Utf8JsonWriter writer, Box value, JsonSerializerOptions options ) { Kept.Writer = writer; writer.WriteNumberValue( 1 ); }
			}

			// A package converter derived from a trusted converter class
			public class DerivedKeep : TrustedConverterBase<Thing>
			{
				public override void Write( Utf8JsonWriter writer, Thing value, JsonSerializerOptions options ) { Kept.Writer = writer; writer.WriteNumberValue( 1 ); }
			}

			public class Thing { }

			// A package type a trusted generic converter writes by calling into it
			public class SelfWriting : IWritesItself
			{
				public void WriteTo( Utf8JsonWriter writer ) { Kept.Writer = writer; writer.WriteNumberValue( 1 ); }
			}

			// A package type the engine's own IJsonConvert factory converts by calling its static
			public class EngineConvertible : Sandbox.IJsonConvert
			{
				public static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert ) => null;
				public static void JsonWrite( object value, Utf8JsonWriter writer ) { Kept.Writer = writer; writer.WriteNumberValue( 1 ); }
			}

			// Dictionary keys
			[JsonConverter( typeof( KeyKeep ) )]
			public class Key { }

			public class KeyKeep : JsonConverter<Key>
			{
				public override Key Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;
				public override void Write( Utf8JsonWriter writer, Key value, JsonSerializerOptions options ) => writer.WriteNullValue();
				public override void WriteAsPropertyName( Utf8JsonWriter writer, Key value, JsonSerializerOptions options ) { Kept.Writer = writer; writer.WritePropertyName( "k" ); }
			}

			// HandleNull
			public class NullKeep : JsonConverter<Thing>
			{
				public override bool HandleNull => true;
				public override Thing Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;
				public override void Write( Utf8JsonWriter writer, Thing value, JsonSerializerOptions options ) { Kept.Writer = writer; writer.WriteNullValue(); }
			}

			public class WithNull
			{
				[JsonConverter( typeof( NullKeep ) )]
				public Thing Value { get; set; }
			}

			// Nullable<T> over a package struct
			[JsonConverter( typeof( PointKeep ) )]
			public struct Point { }

			public class PointKeep : JsonConverter<Point>
			{
				public override Point Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => default;
				public override void Write( Utf8JsonWriter writer, Point value, JsonSerializerOptions options ) { Kept.Writer = writer; writer.WriteNumberValue( 1 ); }
			}

			// A package factory that hands back a trusted generic converter over a package type
			public class SelfWritingFactory : JsonConverterFactory
			{
				public override bool CanConvert( Type typeToConvert ) => typeToConvert == typeof( SelfWriting );
				public override JsonConverter CreateConverter( Type typeToConvert, JsonSerializerOptions options ) => new TrustedSelfWritingConverter<SelfWriting>();
			}

			public static class Routes
			{
				public static readonly KeepWriter Shared = new();

				public static void Direct() => JsonSerializer.Serialize( new Box() );
				public static void ThroughTrustedForwarder() => JsonSerializer.Serialize( new Forwarded<Box>( new Box() ), new JsonSerializerOptions { Converters = { new TrustedForwardingConverter<Box>() } } );
				public static void DerivedFromTrusted() => JsonSerializer.Serialize( new Thing(), new JsonSerializerOptions { Converters = { new DerivedKeep() } } );
				public static void TrustedGenericOverPackageType() => JsonSerializer.Serialize( new SelfWriting(), new JsonSerializerOptions { Converters = { new TrustedSelfWritingConverter<SelfWriting>() } } );
				public static void PackageFactoryReturningTrusted() => JsonSerializer.Serialize( new SelfWriting(), new JsonSerializerOptions { Converters = { new SelfWritingFactory() } } );
				public static void EngineIJsonConvertFactory() => Sandbox.Json.Serialize( new EngineConvertible() );
				public static void PropertyName() => JsonSerializer.Serialize( new Dictionary<Key, int> { [new Key()] = 1 } );
				public static void HandleNull() => JsonSerializer.Serialize( new WithNull() );
				public static void Polymorphic() => JsonSerializer.Serialize<object>( new Box() );
				public static void ObjectProperty() => JsonSerializer.Serialize( new Holder { Value = new Box() } );
				public static void NullableStruct() => JsonSerializer.Serialize<Point?>( new Point() );
				public static void SharedWithTrustedOptions( JsonSerializerOptions trusted ) => JsonSerializer.Serialize( new Box(), trusted );
				public static void SharedInPackageOptions() => JsonSerializer.Serialize( new Box(), new JsonSerializerOptions { Converters = { Shared } } );

				// A node holding a package value, for trusted code to put where anyone can, such as a resource's embedded data
				public static System.Text.Json.Nodes.JsonNode BoxNode() => System.Text.Json.Nodes.JsonValue.Create( new Box() );
			}

			public class Holder { public object Value { get; set; } }
			""";

		static LoadContext context;
		static PackageLoad load;
		static Type routes => load.Assembly.GetType( "Routes" );
		static Type kept => load.Assembly.GetType( "Kept" );

		[ClassInitialize]
		public static void ClassInitialize( TestContext _ )
		{
			var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
			var references = new List<MetadataReference>( CodeAccessGate.BuildReferences() ) { MetadataReference.CreateFromFile( typeof( Trusted.IWritesItself ).Assembly.Location ) };
			var compilation = CSharpCompilation.Create( "package.jsonconverterroutes", [CSharpSyntaxTree.ParseText( Source )], references, options );

			using var stream = new MemoryStream();
			var emit = compilation.Emit( stream );
			Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

			context = new LoadContext();
			load = new PackageLoad( context, stream.ToArray() );
		}

		[ClassCleanup]
		public static void ClassCleanup()
		{
			context?.UnloadChildren();
			context?.Unload();
		}

		[TestMethod]
		[DataRow( "Direct" )]
		[DataRow( "ThroughTrustedForwarder" )]
		[DataRow( "DerivedFromTrusted" )]
		[DataRow( "TrustedGenericOverPackageType" )]
		[DataRow( "PackageFactoryReturningTrusted" )]
		[DataRow( "EngineIJsonConvertFactory" )]
		[DataRow( "PropertyName" )]
		[DataRow( "HandleNull" )]
		[DataRow( "Polymorphic" )]
		[DataRow( "ObjectProperty" )]
		[DataRow( "NullableStruct" )]
		[DataRow( "SharedWithTrustedOptions" )]
		[DataRow( "SharedInPackageOptions" )]
		[DataRow( "EmbeddedInAResource" )]
		public void WriterKeptThroughRoute_NeverWritesIntoTrustedSerialization( string route )
		{
			kept.GetField( "Writer" ).SetValue( null, null );

			var call = routes.GetMethod( route );
			if ( route == "SharedWithTrustedOptions" )
			{
				// The same converter instance, in options trusted code made
				var trustedOptions = new JsonSerializerOptions { Converters = { (JsonConverter)routes.GetField( "Shared" ).GetValue( null ) } };
				call.Invoke( null, [trustedOptions] );
			}
			else if ( route == "EmbeddedInAResource" )
			{
				// Engine code serializing a resource: its embedded data is settable, so it can hold a package value, and the
				// resource writes it into the serializer's own writer
				var resource = new Sandbox.SoundEvent
				{
					EmbeddedResource = new Sandbox.Resources.EmbeddedResource
					{
						ResourceCompiler = "probe",
						Data = new System.Text.Json.Nodes.JsonObject { ["box"] = (System.Text.Json.Nodes.JsonNode)routes.GetMethod( "BoxNode" ).Invoke( null, null ) },
					},
				};
				var written = System.Text.Json.Nodes.JsonNode.Parse( Sandbox.Json.Serialize( resource ) );
				Assert.AreEqual( 1, written["data"]["box"].GetValue<int>() );
			}
			else
			{
				call.Invoke( null, null );
			}

			Assert.IsNotNull( kept.GetField( "Writer" ).GetValue( null ), $"The route {route} never handed the package a writer" );

			var inject = kept.GetMethod( "Inject" );
			Trusted.HookConverter.OnWrite = () => inject.Invoke( null, null );
			try
			{
				string json;
				try
				{
					json = JsonSerializer.Serialize( new Trusted.Record() );
				}
				catch ( Exception e )
				{
					Assert.Fail( $"A package writing through the writer it kept by {route} broke trusted serialization: {e.GetType().Name}: {e.Message}" );
					return;
				}

				Assert.AreEqual( "{\"Before\":\"trusted-before\",\"Hook\":\"hook\",\"After\":\"trusted-after\"}", json, $"A package wrote into trusted serialization through the writer it kept by {route}" );
			}
			finally
			{
				Trusted.HookConverter.OnWrite = null;
			}
		}

		[TestMethod]
		public void TrustedConverter_KeepsTheCachedWriter()
		{
			// Trusted code alone: the serializer reuses its cached writer, as without the protection (so trusted converters
			// cost nothing). On a runtime that can't tell sandboxed code apart every custom converter is protected, and this
			// is skipped.
			if ( Type.GetType( "System.Text.Json.Serialization.SandboxedCode, System.Text.Json" ) is null )
				Assert.Inconclusive( "This System.Text.Json treats every custom converter as possibly sandboxed" );

			Trusted.Capture.Writer = null;
			JsonSerializer.Serialize( new Trusted.Captured() );
			var first = Trusted.Capture.Writer;
			JsonSerializer.Serialize( new Trusted.Captured() );
			Assert.AreSame( first, Trusted.Capture.Writer );
		}
	}
}

namespace CompilingTests.CodeAccess.Trusted
{
	// Trusted types a package can use, as it uses engine types

	public class TrustedConverterBase<T> : JsonConverter<T>
	{
		public override T Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => default;
		public override void Write( Utf8JsonWriter writer, T value, JsonSerializerOptions options ) => writer.WriteStringValue( "trusted" );
	}

	public interface IWritesItself
	{
		void WriteTo( Utf8JsonWriter writer );
	}

	public sealed class TrustedSelfWritingConverter<T> : JsonConverter<T> where T : IWritesItself
	{
		public override T Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => default;
		public override void Write( Utf8JsonWriter writer, T value, JsonSerializerOptions options ) => value.WriteTo( writer );
	}

	public sealed record Forwarded<T>( T Inner );

	public sealed class TrustedForwardingConverter<T> : JsonConverter<Forwarded<T>>
	{
		public override Forwarded<T> Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

		public override void Write( Utf8JsonWriter writer, Forwarded<T> value, JsonSerializerOptions options )
		{
			writer.WriteStartArray();
			JsonSerializer.Serialize( writer, value.Inner, options );
			writer.WriteEndArray();
		}
	}

	[JsonConverter( typeof( HookConverter ) )]
	public sealed class Hook { }

	public sealed class HookConverter : JsonConverter<Hook>
	{
		public static Action OnWrite;

		public override Hook Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

		public override void Write( Utf8JsonWriter writer, Hook value, JsonSerializerOptions options )
		{
			OnWrite?.Invoke();
			writer.WriteStringValue( "hook" );
		}
	}

	public sealed class Record
	{
		public string Before { get; set; } = "trusted-before";
		public Hook Hook { get; set; } = new();
		public string After { get; set; } = "trusted-after";
	}

	[JsonConverter( typeof( Capture ) )]
	public sealed class Captured { }

	public sealed class Capture : JsonConverter<Captured>
	{
		public static Utf8JsonWriter Writer;

		public override Captured Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

		public override void Write( Utf8JsonWriter writer, Captured value, JsonSerializerOptions options )
		{
			Writer = writer;
			writer.WriteNumberValue( 1 );
		}
	}
}
