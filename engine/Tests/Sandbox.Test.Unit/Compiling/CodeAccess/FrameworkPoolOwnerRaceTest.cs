using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Framework owners of arrays from ArrayPool<T>.Shared that package code can call. The runtime only gives package IL its own
// pool: framework code a package calls still rents from the process-wide one. JsonDocument.Parse( string ) keeps its UTF-8
// copy in such an array and returns it to the shared pool on Dispose, and nothing stops a read racing the Dispose: the
// reader then reads the array while trusted code that rented it next fills it.
[TestClass]
[DoNotParallelize]
public class FrameworkPoolOwnerRaceTest
{
	const string Source = """
		using System.Text.Json;
		using System.Threading.Tasks;

		public static class JsonRace
		{
			static JsonDocument doc;
			public static volatile bool Started;

			public static Task<string> Start( string json )
			{
				Started = false;
				doc = JsonDocument.Parse( json );
				var root = doc.RootElement;
				return Task.Delay( 0 ).ContinueWith( _ =>
				{
					Started = true;
					try { return root.GetString(); }
					catch { return null; }
				} );
			}

			public static void Dispose() => doc.Dispose();
		}
		""";

	[TestMethod]
	public void JsonDocumentRead_RacingDispose_NeverSeesWhatTrustedCodeRentsNext()
	{
		var gate = CodeAccessGate.Verify( Source );
		Assert.IsFalse( gate.EmitFailed, gate.ToString() );
		Assert.AreEqual( 0, gate.Denied.Count, $"the package must pass the access check: {gate}" );

		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.jsonrace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );
		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		var context = new LoadContext();
		try
		{
			var probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "JsonRace" );
			System.Console.WriteLine( $"runtime {typeof( object ).Assembly.Location}, package context sandboxed: {SandboxedLoadContext.Is( System.Runtime.Loader.AssemblyLoadContext.GetLoadContext( probe.Assembly ) )}" );
			var start = probe.GetMethod( "Start" );
			var dispose = probe.GetMethod( "Dispose" );
			var started = probe.GetField( "Started" );

			const int Length = 1024 * 1024;
			var json = "\"" + new string( 'a', Length ) + "\"";
			var leaks = 0;
			var won = 0;
			var watch = Stopwatch.StartNew();

			// On a runtime that pools the document's memory this hits within the first few attempts
			for ( var attempt = 0; attempt < 12 && watch.Elapsed.TotalSeconds < 10; attempt++ )
			{
				var task = (Task<string>)start.Invoke( null, [json] );
				while ( !(bool)started.GetValue( null ) ) Thread.SpinWait( 10 );
				Thread.SpinWait( attempt % 10 * 2000 );

				// The package disposes, then the engine rents on the same thread and fills the array with its own data
				dispose.Invoke( null, null );
				var secret = ArrayPool<byte>.Shared.Rent( Length + 2 );
				secret.AsSpan().Fill( (byte)'S' );

				var read = task.Result;
				ArrayPool<byte>.Shared.Return( secret );

				if ( read is null ) continue;
				won++;
				var seen = read.Count( c => c == 'S' );
				if ( seen > 0 )
				{
					leaks++;
					System.Console.WriteLine( $"attempt {attempt}: the package read {seen} bytes trusted code wrote into the shared pool array" );
					break;
				}
			}

			System.Console.WriteLine( $"reads that ran past the Dispose: {won}, of them leaking: {leaks}" );
			Assert.AreEqual( 0, leaks, "A package read an array from ArrayPool<byte>.Shared after trusted code rented and filled it" );
		}
		finally
		{
			context.UnloadChildren();
			context.Unload();
		}
	}
}
