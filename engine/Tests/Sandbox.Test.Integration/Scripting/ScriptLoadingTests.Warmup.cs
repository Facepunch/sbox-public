using System;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	private const string MethodSource = """
		int calls = 0;
		int ReadCalls() { return calls; }
		int Next() { return ++calls; }
		class MethodProbe { public static int Read() { return 1; } }
		""";

	/// <summary>
	/// Publishing functions leaves their side effects until the first explicit invocation.
	/// </summary>
	[TestMethod]
	public void UnnamedLoadDoesNotExecuteMethods()
	{
		Assert.IsTrue( Game.Scripting.Load( MethodSource ), Game.Scripting.LastError?.ToString() );
		Assert.AreEqual( 0, Game.Scripting.Run<int>( "return ReadCalls();" ) );
		Assert.AreEqual( 1, Game.Scripting.Run<int>( "return Next();" ) );
		Assert.AreEqual( 1, Game.Scripting.Run<int>( "return ReadCalls();" ) );
	}

	/// <summary>
	/// A named file publishes its class before the first script call compiles the method body.
	/// </summary>
	[TestMethod]
	public void NamedLoadCompilesMethodOnFirstCall()
	{
		var loaded = Game.Scripting.LoadFile( "warm.csx", MethodSource );
		Assert.IsTrue( loaded.Success, string.Join( "; ", loaded.Diagnostics ) );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "MethodProbe" ) );
		var read = Game.Scripting.CreateScript( "return MethodProbe.Read();" );
		var before = Breen.ScriptSystem.CurrentThreadMethodCompilationTime;
		Assert.AreEqual( 1, read.RunAndReturn<int>(), read.LastError?.Message );
		var after = Breen.ScriptSystem.CurrentThreadMethodCompilationTime;
		Assert.IsTrue( after > before, "The first call should compile the deferred method." );
		Assert.AreEqual( 1, read.RunAndReturn<int>(), read.LastError?.Message );
		Assert.AreEqual( after, Breen.ScriptSystem.CurrentThreadMethodCompilationTime );
		Assert.AreEqual( 0, Game.Scripting.Run<int>( "return ReadCalls();" ) );
	}

	/// <summary>
	/// The startup barrier prepares the branch and its private helper without touching game state.
	/// A subsequent live install still compiles its method on demand.
	/// </summary>
	[TestMethod]
	public void StartupPreparesFirstBranchButLiveInstallStaysLazy()
	{
		var scripts = Game.Scripting;
		var loaded = scripts.LoadFile( "startup.csx", "class StartupBranchProbe { int calls; int Next() => ++calls; public int Run(bool active) => active ? Next() : calls; }" );
		Assert.IsTrue( loaded.Success, string.Join( "; ", loaded.Diagnostics ) );
		var entry = Game.TypeLibrary.GetType( "StartupBranchProbe" ).TargetType;
		Sandbox.Tasks.AsyncPump.RunSynchronously( () => scripts.PrepareStartupMethodsAsync( default ) );
		var before = Breen.ScriptSystem.CurrentThreadMethodCompilationTime;
		var run = entry.GetMethod( "Run" ).CreateDelegate<Func<bool, int>>( Activator.CreateInstance( entry ) );
		Assert.AreEqual( 1, run( true ) );
		Assert.AreEqual( before, Breen.ScriptSystem.CurrentThreadMethodCompilationTime );

		Assert.IsTrue( scripts.LoadFile( "live.csx", "class LiveInstallProbe { public static int Added() => 42; }" ).Success );
		var added = Game.TypeLibrary.GetType( "LiveInstallProbe" ).TargetType.GetMethod( "Added" ).CreateDelegate<Func<int>>();
		before = Breen.ScriptSystem.CurrentThreadMethodCompilationTime;
		Assert.AreEqual( 42, added() );
		Assert.IsTrue( Breen.ScriptSystem.CurrentThreadMethodCompilationTime > before );
	}

	/// <summary>
	/// A structural edit replaces a frequently called method and publishes the new type to the game.
	/// </summary>
	[TestMethod]
	public void StructuralEditReplacesFrequentlyCalledMethod()
	{
		var loaded = Game.Scripting.LoadFile( "methods.csx", MethodSource );
		Assert.IsTrue( loaded.Success, string.Join( "; ", loaded.Diagnostics ) );
		var originalType = Game.TypeLibrary.GetType( "MethodProbe" ).TargetType;
		var read = Game.Scripting.CreateScript( "return MethodProbe.Read();" );

		for ( int i = 0; i < 64; i++ )
		{
			Assert.AreEqual( 1, read.RunAndReturn<int>(), read.LastError?.Message );
		}

		var updated = Game.Scripting.LoadFile( "methods.csx", "class MethodProbe { public int Added; public static int Read() { return 2; } }" );
		Assert.IsTrue( updated.Success, string.Join( "; ", updated.Diagnostics ) );
		Assert.AreNotSame( originalType, Game.TypeLibrary.GetType( "MethodProbe" ).TargetType );
		Assert.AreEqual( 2, Game.Scripting.Run<int>( "return MethodProbe.Read();" ) );
	}
}
