using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sandbox.Engine;
using Sandbox.Internal;

namespace Sandbox.Tests;

/// <summary>
/// The serializer hands a converter the writer it caches for the thread, and the runtime only withholds it from converters
/// whose code can come from a sandboxed context. Script code runs as trusted code, so no script type may become a converter,
/// and the engine's converter for an <see cref="IJsonConvert"/> type gives a script class over a package's <c>JsonWrite</c> a
/// writer of its own (<see cref="Json.JsonWriteNeedsOwnWriter(Type)"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ScriptJsonWriterTests
{
	public TestContext TestContext { get; set; }

	private GlobalContext previous;
	private GlobalContext context;

	static readonly Lazy<TypeLibrary> SharedLibrary = new( CreateLibrary );

	static TypeLibrary CreateLibrary()
	{
		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );
		library.AddAssembly( typeof( ScriptJsonWriterTests ).Assembly, false );
		return library;
	}

	[TestInitialize]
	public void Initialize()
	{
		previous = GlobalContext.Current;
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = SharedLibrary.Value };
	}

	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current = previous;
	}

	/// <summary>
	/// Where a script would keep a writer it was handed.
	/// </summary>
	[Expose]
	public sealed class WriterSink
	{
		public readonly List<Utf8JsonWriter> Writers = new();

		public void Keep( Utf8JsonWriter writer ) => Writers.Add( writer );
	}

	[JsonConverter( typeof( RecordWriter ) )]
	sealed class Recorded { }

	// Trusted code's converter: records the writer trusted serialization is handed, and writes nothing else through it
	sealed class RecordWriter : JsonConverter<Recorded>
	{
		[ThreadStatic] public static Utf8JsonWriter Last;

		public override Recorded Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options ) => null;

		// Run before it writes, for a test to write through a writer game code kept
		[ThreadStatic] public static Action OnWrite;

		public override void Write( Utf8JsonWriter writer, Recorded value, JsonSerializerOptions options )
		{
			Last = writer;
			OnWrite?.Invoke();
			writer.WriteNullValue();
		}
	}

	static Utf8JsonWriter TrustedWriter()
	{
		RecordWriter.Last = null;
		JsonSerializer.Serialize( new Recorded() );
		Assert.IsNotNull( RecordWriter.Last );
		return RecordWriter.Last;
	}

	/// <summary>
	/// Public engine converters exist for packages, whose classes the runtime recognises. A script can't derive from them,
	/// or from any other converter.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( TagSet.JsonConvert ) )]
	[DataRow( typeof( Json.PointerJsonConverter ) )]
	[DataRow( typeof( JsonConverter<int> ) )]
	[DataRow( typeof( JsonConverterFactory ) )]
	[DataRow( typeof( JsonStringEnumConverter<JsonValueKind> ) )]
	public void ConvertersAreNotDerivable( Type converter )
	{
		Assert.IsFalse( TypeLibraryScriptResolver.IsDerivable( converter ) );
	}

	/// <summary>
	/// Every way a script file could get its own code handed a writer: deriving an engine converter and adding it to options,
	/// naming a converter in an attribute, and the engine's own converter hook. Each file is refused. Should one ever load, the
	/// writer its code kept must not be the one trusted serialization on this thread uses next (compared, never written to).
	/// </summary>
	[TestMethod]
	[DataRow( """
		using System.Text.Json;
		public class KeepTags : TagSet.JsonConvert
		{
			WriterSink sink;
			public KeepTags( WriterSink sink ) { this.sink = sink; }
			public override void Write( Utf8JsonWriter writer, TagSet value, JsonSerializerOptions options ) { sink.Keep( writer ); writer.WriteStringValue( "k" ); }
		}
		""", """
		var options = new System.Text.Json.JsonSerializerOptions();
		options.Converters.Add( new KeepTags( Sink ) );
		return System.Text.Json.JsonSerializer.Serialize<TagSet>( new TagSet(), options );
		""", "SCR_TYPE The host has not approved a parameterless base constructor", DisplayName = "TagSet.JsonConvert subclass" )]
	[DataRow( """
		using System.Text.Json;
		public class KeepPointers : Json.PointerJsonConverter
		{
			WriterSink sink;
			public KeepPointers( WriterSink sink ) { this.sink = sink; }
			public override void Write( Utf8JsonWriter writer, Json.Pointer value, JsonSerializerOptions options ) { sink.Keep( writer ); writer.WriteStringValue( "k" ); }
		}
		""", """
		var options = new System.Text.Json.JsonSerializerOptions();
		options.Converters.Add( new KeepPointers( Sink ) );
		return System.Text.Json.JsonSerializer.Serialize<Json.Pointer>( Json.Pointer.Root, options );
		""", "SCR_TYPE The host has not approved a parameterless base constructor", DisplayName = "Json.PointerJsonConverter subclass" )]
	[DataRow( """
		using System.Text.Json.Serialization;
		public class Holder { [JsonConverter( typeof( TagSet.JsonConvert ) )] public TagSet Tags { get; set; } }
		""", """
		return System.Text.Json.JsonSerializer.Serialize<Holder>( new Holder { Tags = new TagSet() } );
		""", "SCR_TYPE Attribute type 'JsonConverter' is unavailable", DisplayName = "Converter attribute" )]
	[DataRow( """
		using System.Text.Json;
		public class Hooked : IJsonConvert
		{
			public static object JsonRead( ref Utf8JsonReader reader, System.Type typeToConvert ) => null;
			public static void JsonWrite( object value, Utf8JsonWriter writer ) { writer.WriteNullValue(); }
		}
		""", """
		return Json.Serialize( new Hooked() );
		""", "SCR_DEPENDENCY 'Hooked' requires unavailable type 'IJsonConvert'", DisplayName = "IJsonConvert" )]
	public void ScriptCodeIsNeverHandedAWriter( string declarations, string use, string why )
	{
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = CreateLibrary(), ReplaceScriptAssembly = ( _, _ ) => null };

		var loaded = context.Scripting.LoadFile( "converter.csx", declarations );
		TestContext.WriteLine( $"loaded={loaded.Success} {string.Join( "; ", loaded.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) )}" );

		var sink = new WriterSink();
		if ( loaded.Success )
		{
			var script = context.Scripting.CreateScript( use );
			if ( use.Contains( "Sink" ) )
				script.SetArgument( "Sink", sink );

			var ran = script.Run();
			TestContext.WriteLine( $"ran={ran} error={script.LastError}" );
		}

		var trusted = TrustedWriter();
		foreach ( var writer in sink.Writers )
		{
			Assert.AreNotSame( trusted, writer, "A script kept the writer trusted serialization on this thread uses next" );
		}

		Assert.IsFalse( loaded.Success, "A script file made its own code a converter" );
		StringAssert.Contains( string.Join( "; ", loaded.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) ), why, "The script file was refused for another reason" );
	}

	// A package's IJsonConvert, whose JsonWrite keeps the writer it's handed
	const string PackageConvertSource = """
		using System;
		using System.Text.Json;

		public class KeepConvert : Sandbox.IJsonConvert
		{
			public static Utf8JsonWriter Kept;
			public int Value = 5;

			public static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert ) => null;

			public static void JsonWrite( object value, Utf8JsonWriter writer )
			{
				Kept = writer;
				writer.WriteStartObject();
				writer.WriteNumber( "value", ((KeepConvert)value).Value );
				writer.WriteString( "text", "a<b" );
				writer.WriteEndObject();
			}
		}

		public static class Entry
		{
			public static string Write( object value ) => Sandbox.Json.Serialize( value );
		}

		// Package types whose JsonWrite is the engine's
		public class PackageComponent : Sandbox.Component { }
		public class PackageResource : Sandbox.GameResource { }

		// A package type deriving from an engine implementer that implements the interface again, with its own JsonWrite
		public class Reimplemented : Sandbox.Component, Sandbox.IJsonConvert
		{
			public static Utf8JsonWriter Kept;

			public static new object JsonRead( ref Utf8JsonReader reader, Type typeToConvert ) => null;

			public static new void JsonWrite( object value, Utf8JsonWriter writer )
			{
				Kept = writer;
				writer.WriteStringValue( "own" );
			}
		}
		""";

	static System.Reflection.Assembly keepConvertPackage;

	/// <summary>
	/// A script class deriving from a package's IJsonConvert: the engine's converter for it calls the package's JsonWrite, and
	/// the runtime can't tell the script type is game code (its assembly isn't marked, and the runtime doesn't look at a type
	/// argument's bases). Every engine entry point that reaches that converter must hand the package a writer of its own, and
	/// the output must be what it writes.
	/// </summary>
	[TestMethod]
	[DataRow( "return Json.ToNode( new FromKeep() ).ToJsonString();", false, DisplayName = "Json.ToNode" )]
	[DataRow( "return Json.Serialize( new FromKeep() );", true, DisplayName = "Json.Serialize" )]
	[DataRow( "return Entry.Write( new FromKeep() );", true, DisplayName = "From package code" )]
	public async Task ScriptOverAPackageIJsonConvert_NeverHandsItTheTrustedWriter( string use, bool engineOptions )
	{
		keepConvertPackage ??= await CompilingTests.CodeAccess.R8StreamBridgeBreakTest.Compile( "scriptjson.keepconvert", PackageConvertSource );
		var library = CreateLibrary();
		library.AddAssembly( keepConvertPackage, true );
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = library, ReplaceScriptAssembly = ( _, _ ) => null };
		try
		{
			// The engine's options belong to a context
			Json.Initialize();

			var loaded = context.Scripting.LoadFile( "fromkeep.csx", "public class FromKeep : KeepConvert { }" );
			Assert.IsTrue( loaded.Success, string.Join( "; ", loaded.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) ) );

			var scriptType = context.TypeLibrary.GetType( "FromKeep" ).TargetType;
			var packageType = keepConvertPackage.GetType( "KeepConvert", true );
			Assert.IsTrue( Json.JsonWriteNeedsOwnWriter( scriptType ), "a script class over a package's JsonWrite" );
			Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( packageType ), "the runtime protects the serializer's writer for a package type itself" );

			var kept = packageType.GetField( "Kept" );
			kept.SetValue( null, null );
			var cached = TrustedWriter();

			var script = context.Scripting.CreateScript( use );
			var json = script.RunAndReturn<string>();
			Assert.IsNull( script.LastError, script.LastError?.ToString() );
			Assert.IsNotNull( kept.GetValue( null ), $"The package's JsonWrite never ran: {json}" );
			var expected = new { value = 5, text = "a<b" };
			Assert.AreEqual( engineOptions ? JsonSerializer.Serialize( expected, Json.options ) : JsonSerializer.Serialize( expected ), json, "The output isn't what JsonWrite wrote" );

			Assert.AreNotSame( cached, kept.GetValue( null ), "The package's JsonWrite was handed the serializer's writer" );
			Assert.AreNotSame( TrustedWriter(), kept.GetValue( null ), "A package kept the writer trusted serialization on this thread uses next" );
		}
		finally
		{
			GlobalContext.Current = previous;
		}
	}

	/// <summary>
	/// The engine's converter for an <see cref="IJsonConvert"/> type writes straight into the serializer's writer unless the
	/// runtime can't tell the <c>JsonWrite</c> is game code: a package component or resource inherits the engine's (the common
	/// case, every reference in a scene or message), and before a package's own <c>JsonWrite</c>, whether it implements the
	/// interface itself or again over an engine implementer, the runtime takes the writer out of reuse. Only a script class over
	/// a package's <c>JsonWrite</c> gets a writer of its own.
	/// </summary>
	[TestMethod]
	public async Task JsonWriteIsJudgedByWhoImplementsIt()
	{
		keepConvertPackage ??= await CompilingTests.CodeAccess.R8StreamBridgeBreakTest.Compile( "scriptjson.keepconvert", PackageConvertSource );
		static Type Package( string name ) => keepConvertPackage.GetType( name, true );

		Assert.AreEqual( typeof( Component ), Json.JsonWriteImplementation( Package( "PackageComponent" ) ).DeclaringType );
		Assert.AreEqual( typeof( Resource ), Json.JsonWriteImplementation( Package( "PackageResource" ) ).DeclaringType );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( Package( "PackageComponent" ) ), "a package component writes through the engine's JsonWrite" );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( Package( "PackageResource" ) ), "a package resource writes through the engine's JsonWrite" );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( typeof( GameObject ) ) || Json.JsonWriteNeedsOwnWriter( typeof( Model ) ) );

		Assert.AreEqual( Package( "KeepConvert" ), Json.JsonWriteImplementation( Package( "KeepConvert" ) ).DeclaringType );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( Package( "KeepConvert" ) ), "a package's own JsonWrite, on a package type" );
		Assert.AreEqual( Package( "Reimplemented" ), Json.JsonWriteImplementation( Package( "Reimplemented" ) ).DeclaringType );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( Package( "Reimplemented" ) ), "a package type implementing the interface again over an engine implementer" );

		// The reimplementing type end to end: its JsonWrite is handed the serializer's own writer, which the runtime retires
		var kept = Package( "Reimplemented" ).GetField( "Kept" );
		kept.SetValue( null, null );
		Json.Initialize();
		var cached = TrustedWriter();
		var json = Json.Serialize( System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( Package( "Reimplemented" ) ) );
		Assert.AreEqual( "\"own\"", json );
		var writer = (Utf8JsonWriter)kept.GetValue( null );
		Assert.AreSame( cached, writer, "The package's JsonWrite didn't get the serializer's writer, so it paid for one of its own" );
		Assert.AreNotSame( TrustedWriter(), writer, "A package kept the writer trusted serialization on this thread uses next" );

		// Writing through it while trusted code serializes on this thread changes nothing there
		RecordWriter.OnWrite = () =>
		{
			try { writer.WriteStringValue( "PKG-INJECTED" ); }
			catch ( Exception ) { }
		};
		try
		{
			Assert.AreEqual( "null", JsonSerializer.Serialize( new Recorded() ) );
		}
		finally
		{
			RecordWriter.OnWrite = null;
		}
	}

	/// <summary>
	/// Script types serialize through the serializer's own converters, which hand a script nothing but its values.
	/// </summary>
	[TestMethod]
	public void ScriptTypesStillSerialize()
	{
		var json = context.Scripting.Run<string>( """
			using System.Text.Json;
			class Row { public int Score { get; set; } public string Name { get; set; } }
			return JsonSerializer.Serialize<Row>( new Row { Score = 3, Name = "a" } );
			""" );

		Assert.AreEqual( """{"Score":3,"Name":"a"}""", json );
	}

	/// <summary>
	/// A script class over a package's <c>JsonWrite</c> in a script file: small files publish a dynamic assembly, large ones (128
	/// declarations and up) an ordinary one in the script engine's own context. Neither is marked sandboxed, so it gets a writer
	/// of its own either way, and a script component, which writes through the engine's <c>JsonWrite</c>, doesn't.
	/// </summary>
	[TestMethod]
	[DataRow( 2, true )]
	[DataRow( 140, false )]
	public async Task ScriptClassesOverAPackageJsonWrite_GetAWriterOfTheirOwn( int declarations, bool dynamic )
	{
		keepConvertPackage ??= await CompilingTests.CodeAccess.R8StreamBridgeBreakTest.Compile( "scriptjson.keepconvert", PackageConvertSource );
		var library = CreateLibrary();
		library.AddAssembly( keepConvertPackage, true );
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = library, ReplaceScriptAssembly = ( _, _ ) => null };

		var source = "public class BatchKeep : KeepConvert { }\npublic class BatchComponent : Component { }\n"
			+ string.Join( "\n", Enumerable.Range( 1, declarations - 2 ).Select( i => $"public class BatchFiller{i} {{ public int X; }}" ) );
		var result = context.Scripting.LoadFile( $"batch{declarations}.csx", source );
		Assert.IsTrue( result.Success, string.Join( "; ", result.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) ) );

		var type = context.TypeLibrary.GetType( "BatchKeep" )?.TargetType;
		Assert.IsNotNull( type );
		Assert.AreEqual( dynamic, type.Assembly.IsDynamic, "The batch didn't publish the kind of assembly this case is for" );
		if ( !dynamic )
		{
			Assert.AreNotEqual( AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext( type.Assembly ) );
		}

		Assert.IsTrue( Json.JsonWriteNeedsOwnWriter( type ) );
		Assert.IsFalse( Json.JsonWriteNeedsOwnWriter( context.TypeLibrary.GetType( "BatchComponent" ).TargetType ) );
	}
}
