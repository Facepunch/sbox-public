using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// A runtime-async method has no Task-returning body of its own: the runtime generates one, a thunk that calls the async
// body. Generated for a package's method, that thunk counts as the package's code, and the method still gets the
// package's pool however it's entered. Fails on a runtime without the sandbox hook.
[TestClass]
[DoNotParallelize]
public class SandboxedAsyncThunkTest
{
	const string Source = """
		using System.Buffers;
		using System.Threading.Tasks;

		public static class Probe
		{
			public static async Task<object> Suspending() { await Task.Yield(); return ArrayPool<byte>.Shared; }
			public static async Task<object> Completing() { await Task.CompletedTask; return ArrayPool<byte>.Shared; }
			public static async ValueTask<object> Value() { await Task.Yield(); return ArrayPool<byte>.Shared; }

			// Runtime-async code calling runtime-async code: the callee's async body directly
			public static async Task<object> Nested() => await Suspending();
		}
		""";

	[TestMethod]
	public async Task RuntimeAsyncPackageMethod_GetsThePackagePool()
	{
		var parse = CSharpParseOptions.Default.WithFeatures( [new KeyValuePair<string, string>( "runtime-async", "on" )] );
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.asyncthunkprobe", [CSharpSyntaxTree.ParseText( Source, parse )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		var context = new LoadContext();
		try
		{
			var probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
			Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "the package context isn't sandboxed" );

			// The compiler this project references emits them: one that stopped would leave nothing here to test
			if ( (probe.GetMethod( "Suspending" ).MethodImplementationFlags & MethodImplAttributes.Async) == 0 )
				Assert.Fail( "The compiler didn't emit runtime-async methods, so there's no generated thunk to test" );

			foreach ( var name in new[] { "Suspending", "Completing", "Nested" } )
			{
				var pool = await (Task<object>)probe.GetMethod( name ).Invoke( null, null );
				Assert.AreNotSame( ArrayPool<byte>.Shared, pool, $"{name} got the process-wide pool" );
			}

			var value = await (ValueTask<object>)probe.GetMethod( "Value" ).Invoke( null, null );
			Assert.AreNotSame( ArrayPool<byte>.Shared, value, "Value got the process-wide pool" );
		}
		finally
		{
			context.UnloadChildren();
			context.Unload();
		}
	}
}
