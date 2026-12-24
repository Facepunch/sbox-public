using System;
using System.Buffers;
using System.IO;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// JsonDocument holds arrays rented from ArrayPool<byte>.Shared and returns them in Dispose, without waiting for a read
// already under way on another thread. A package that reads on one of its threads while it disposes on another goes on
// using the array after the pool hands it to trusted code, and reads what trusted code writes there. Loaded the way the
// engine loads a package. The test runs the race a bounded number of times and fails on the first hit. DeflateStream's
// case is in DeflateStreamEscapeTest.
[TestClass]
[DoNotParallelize]
public class DisposeRaceEscapeTest
{
	const string Source = """
		using System;
		using System.IO;
		using System.IO.Compression;
		using System.Text.Json;
		using System.Threading.Tasks;

		public static class Probe
		{
			public static JsonDocument Parse( int length ) => JsonDocument.Parse( "\"" + new string( 'a', length ) + "\"" );

			public static volatile bool Reading;

			// Reads the element on a pool thread until the document is disposed, and returns the last text it read
			public static Task<string> ReadOnPool( JsonDocument document )
			{
				Reading = false;
				var element = document.RootElement;
				return Task.Delay( 0 ).ContinueWith( _ =>
				{
					string last = null;
					Reading = true;
					try { while ( true ) last = element.GetRawText(); }
					catch ( Exception ) { return last; }
				} );
			}

			public static void Dispose( IDisposable disposable ) => disposable.Dispose();
		}
		""";

	const string Marker = "TRUSTED-SECRET!!";
	const int Attempts = 200;
	const int JsonAttempts = 40;

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.disposeraceprobe", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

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
	public void DisposedJsonDocument_NeverShowsAPackageWhatTrustedCodeWroteToItsArray()
	{
		const int Length = 1_000_000;
		var marker = System.Text.Encoding.ASCII.GetBytes( Marker );
		var started = probe.GetField( "Reading" );

		// On a runtime that pools the document's memory this hits within the first few attempts
		for ( var attempt = 1; attempt <= JsonAttempts; attempt++ )
		{
			var document = probe.GetMethod( "Parse" ).Invoke( null, [Length] );
			var reading = (Task<string>)probe.GetMethod( "ReadOnPool", [typeof( System.Text.Json.JsonDocument )] ).Invoke( null, [document] );
			var waited = System.Diagnostics.Stopwatch.StartNew();
			while ( !(bool)started.GetValue( null ) )
			{
				Assert.IsTrue( waited.Elapsed.TotalSeconds < 10, "The reader never started" );
				Thread.SpinWait( 100 );
			}
			probe.GetMethod( "Dispose" ).Invoke( null, [document] );

			// Trusted code on this thread rents a buffer of that size right after
			var secret = ArrayPool<byte>.Shared.Rent( Length );
			for ( var i = 0; i < secret.Length; i++ )
				secret[i] = marker[i % marker.Length];
			Thread.SpinWait( 20000 );
			ArrayPool<byte>.Shared.Return( secret );

			var last = reading.GetAwaiter().GetResult();
			Assert.IsFalse( last?.Contains( Marker ) ?? false, $"Attempt {attempt}: a package's JsonElement read text trusted code wrote into an ArrayPool<byte>.Shared array after the document returned it" );
		}
	}
}
