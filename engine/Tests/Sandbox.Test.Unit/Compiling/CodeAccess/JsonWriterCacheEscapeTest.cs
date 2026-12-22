using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// JsonSerializer.Serialize hands a converter the thread's cached Utf8JsonWriter, whose buffer is rented from
// ArrayPool<byte>.Shared. A package converter can keep that writer and write through it from another thread while
// trusted code serializes on the first one: its bytes land in trusted code's pooled buffer and output, or break it.
// Loaded the way the engine loads a package; fails while a converter can keep the cached writer.
[TestClass]
[DoNotParallelize]
public class JsonWriterCacheEscapeTest
{
	const string Source = """
		using System;
		using System.Text.Json;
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

		public static class Probe
		{
			public static volatile bool Stop;
			public static volatile bool Injecting;

			public static string Capture() => JsonSerializer.Serialize( new Box() );

			public static Task Inject() => Task.Delay( 0 ).ContinueWith( _ =>
			{
				var writer = KeepWriter.Kept;
				Injecting = true;
				while ( !Stop )
				{
					try { writer.WriteStringValue( "PKG-INJECTED" ); }
					catch ( Exception ) { }
				}
			} );
		}
		""";

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.jsonwriterprobe", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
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
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "The package's context isn't sandboxed" );
	}

	[TestMethod]
	public void KeptConverterWriter_NeverReachesTrustedSerialization()
	{
		probe.GetMethod( "Capture" ).Invoke( null, null );
		var injecting = (Task)probe.GetMethod( "Inject" ).Invoke( null, null );
		var started = probe.GetField( "Injecting" );
		var waited = System.Diagnostics.Stopwatch.StartNew();
		while ( !(bool)started.GetValue( null ) )
		{
			Assert.IsTrue( waited.Elapsed.TotalSeconds < 10, "The injecting thread never started" );
			Thread.SpinWait( 100 );
		}

		var records = Enumerable.Range( 0, 20000 ).Select( i => $"trusted-record-{i}" ).ToArray();
		var expected = string.Join( ",", records.Select( x => $"\"{x}\"" ) );

		try
		{
			// On a runtime that hands the converter the cached writer this breaks within the first few runs
			for ( var run = 1; run <= 30; run++ )
			{
				string json;
				try
				{
					json = JsonSerializer.Serialize( records );
				}
				catch ( Exception e )
				{
					Assert.Fail( $"Run {run}: a package writing through a kept converter writer broke trusted serialization: {e.GetType().Name}: {e.Message}" );
					return;
				}

				Assert.AreEqual( $"[{expected}]", json, $"Run {run}: trusted output was changed by a package writing through a kept converter writer" );
			}
		}
		finally
		{
			probe.GetField( "Stop" ).SetValue( null, true );
			injecting.GetAwaiter().GetResult();
		}
	}
}
