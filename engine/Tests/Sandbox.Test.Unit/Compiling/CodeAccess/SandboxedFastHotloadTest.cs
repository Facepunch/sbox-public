using System.Buffers;
using System.Reflection;
using System.Runtime.Loader;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code that reaches the editor's fast hotload. PackageLoader loads the incoming assembly into a sandboxed context,
// then ILHotload copies the changed method bodies into DynamicMethods and detours the loaded methods to them. Those
// DynamicMethods have to stay sandboxed code: they run the package's new source.
[TestClass]
[DoNotParallelize]
public class SandboxedFastHotloadTest
{
	static string Source( string body ) => $$"""
		using System;
		using System.Buffers;
		using System.Threading.Tasks;

		public static class Probe
		{
			public static object Pool() { {{body}} }
			public static object Instance() => new Holder().Get();
			public static object Struct() => new Value().Get();
			public static object Lambda() => Make()();
			static Func<object> Make() => () => { {{body}} };
			public static object Async() => GetAsync().Result;
			static async Task<object> GetAsync() { await Task.CompletedTask; {{body}} }
			public static object Property() => Holder.Prop;
			public static object Nested() => Outer.Inner.Get();
		}

		public class Holder { public object Get() { {{body}} } public static object Prop { get { {{body}} } } }
		public struct Value { public int X; public object Get() { {{body}} } }
		public class Outer { public static class Inner { public static object Get() { {{body}} } } }
		""";

	static readonly string[] Probes = ["Pool", "Instance", "Struct", "Lambda", "Async", "Property", "Nested"];

	[TestMethod]
	public async Task FastHotloadedPackageBody_StaysSandboxed()
	{
		var fileSystem = new MemoryFileSystem();
		fileSystem.WriteAllText( "/Probe.cs", Source( "return null;" ) );

		using var group = new CompileGroup( "SandboxedFastHotload" ) { AllowFastHotload = true };
		var compiler = group.GetOrCreateCompiler( "r3.fasthotload" );
		compiler.AddSourceLocation( fileSystem );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		var v1 = compiler.Output.AssemblyData;

		// The edit passes the access check: ArrayPool<T>.Shared is allowed because the runtime redirects it for sandboxed code
		fileSystem.WriteAllText( "/Probe.cs", Source( "return ArrayPool<byte>.Shared;" ) );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		var v2 = compiler.Output.AssemblyData;

		// As PackageLoader.AddAssembly loads both
		var context = new LoadContext();
		try
		{
			var outgoing = context.LoadWithEmbeds( v1, false );
			var incoming = context.LoadWithEmbeds( v2, false );
			Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( outgoing ) ), "the package context isn't sandboxed" );

			// Control: the freshly loaded new version gets the sandbox pool
			object sandboxPool = null;
			foreach ( var name in Probes )
			{
				var fresh = incoming.GetType( "Probe" ).GetMethod( name ).Invoke( null, null );
				Assert.IsNotNull( fresh, name );
				Assert.AreNotSame( ArrayPool<byte>.Shared, fresh, $"control: freshly loaded package code got the stock pool ({name})" );
				sandboxPool ??= fresh;
				Assert.AreSame( sandboxPool, fresh, $"control: package code in one context got two pools ({name})" );
			}

			// The old version returns null before the hotload, so each probe below shows its detour took
			foreach ( var name in Probes )
				Assert.IsNull( outgoing.GetType( "Probe" ).GetMethod( name ).Invoke( null, null ), $"control: the old version ({name})" );

			// As PackageLoader.TryFastHotload does
			using var hotload = new ILHotload( "r3" );
			var previous = ILHotload.IgnoreAttachedDebugger;
			var messages = new System.Text.StringBuilder();
			void Capture( LogEvent e )
			{
				if ( e.Logger == "ILHotload/r3" && e.Level >= LogLevel.Warn )
					messages.AppendLine( e.Message );
			}

			Sandbox.Diagnostics.Logging.OnEmitted += Capture;
			try
			{
				ILHotload.IgnoreAttachedDebugger = true;
				if ( !hotload.Replace( outgoing, outgoing, incoming ) )
				{
					var marker = incoming.GetCustomAttribute<SupportsILHotloadAttribute>();
					Assert.Fail( $"Fast hotload failed. Supported: {hotload.IsSupported}, outgoing: {outgoing.GetName().Version}, expected: {marker?.PreviousAssemblyVersion ?? "no hotload marker"}.\n{messages}" );
				}
			}
			finally
			{
				Sandbox.Diagnostics.Logging.OnEmitted -= Capture;
				ILHotload.IgnoreAttachedDebugger = previous;
			}

			foreach ( var name in Probes )
			{
				var pool = outgoing.GetType( "Probe" ).GetMethod( name ).Invoke( null, null );
				System.Console.WriteLine( $"{name}: {pool?.GetType().ToString() ?? "null (not detoured)"}" );
				Assert.IsNotNull( pool, $"the detour didn't take ({name})" );
				Assert.AreNotSame( ArrayPool<byte>.Shared, pool, $"Fast-hotloaded package code got the process-wide ArrayPool<byte>.Shared ({name})" );
				Assert.AreSame( sandboxPool, pool, $"Fast-hotloaded package code got a pool other than its context's sandbox pool ({name})" );
			}
		}
		finally
		{
			context.UnloadChildren();
			context.Unload();
		}
	}
}
