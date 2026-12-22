using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code loads on any runtime. With the hook it loads into a sandboxed context; without it, unsandboxed, and the
// engine says so once per process. Trusted code loads unmarked either way.
[TestClass]
[DoNotParallelize]
public class SandboxedLoadTest
{
	const string Source = """
		public static class Probe
		{
			public static int Answer() => 42;
		}
		""";

	// Looked up here rather than through SandboxedLoadContext, which is what's under test
	static bool RuntimeHasHook => typeof( AssemblyLoadContext ).GetMethod( "MarkSandboxed", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes ) is not null;

	static byte[] Compile( string name )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( name, [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		return stream.ToArray();
	}

	[TestMethod]
	public void PackageLoad_IsSandboxedWhereTheRuntimeCan()
	{
		var context = new LoadContext();

		try
		{
			var assembly = context.LoadWithEmbeds( Compile( "package.sandboxprobe" ) );
			Assert.AreEqual( RuntimeHasHook, SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ) );
			Assert.AreEqual( 42, assembly.GetType( "Probe" ).GetMethod( "Answer" ).Invoke( null, null ) );
			Assert.AreEqual( 1, context.ChildCount );

			// Without the hook the load said so, and won't again
			if ( !RuntimeHasHook )
				Assert.IsFalse( SandboxRuntime.ReportMissingHook(), "the missing hook wasn't reported" );
		}
		finally
		{
			context.UnloadChildren();
			context.Unload();
		}
	}

	// A runtime without the hook, stood in for by one that throws as UnsafeAccessor does for a member that isn't there
	[TestMethod]
	public void PackageLoad_WithoutTheHook_LoadsUnsandboxedAndWarnsOnce()
	{
		var context = new LoadContext();
		var hook = SandboxedLoadContext.MarkHook;
		var marks = 0;
		SandboxedLoadContext.MarkHook = _ => { marks++; throw new MissingMethodException( "AssemblyLoadContext", "MarkSandboxed" ); };
		SandboxRuntime.ResetReportForTests();

		try
		{
			foreach ( var name in new[] { "package.nohookprobe1", "package.nohookprobe2" } )
			{
				var assembly = context.LoadWithEmbeds( Compile( name ) );
				Assert.IsFalse( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ) );
				Assert.AreEqual( 42, assembly.GetType( "Probe" ).GetMethod( "Answer" ).Invoke( null, null ) );
			}

			Assert.AreEqual( 2, marks, "each package's context was to be marked" );
			Assert.AreEqual( 2, context.ChildCount );
			Assert.IsFalse( SandboxRuntime.ReportMissingHook(), "the missing hook wasn't reported, or is reported again" );
		}
		finally
		{
			SandboxedLoadContext.MarkHook = hook;
			SandboxRuntime.ResetReportForTests();
			context.UnloadChildren();
			context.Unload();
		}
	}

	[TestMethod]
	public void TrustedLoad_LoadsOnEitherRuntime()
	{
		var context = new LoadContext();

		try
		{
			var assembly = context.LoadWithEmbeds( Compile( "sandboxrequired.trustedprobe" ), sandboxed: false );
			Assert.IsFalse( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ) );
			Assert.AreEqual( 42, assembly.GetType( "Probe" ).GetMethod( "Answer" ).Invoke( null, null ) );
		}
		finally
		{
			context.UnloadChildren();
			context.Unload();
		}
	}
}
