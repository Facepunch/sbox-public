using NativeEngine;
using Sandbox.Engine;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class ConsoleScriptCommandTests
{
	MemoryFileSystem _scripts;
	BaseFileSystem _previousMount;
	string _savedBindings;

	[TestInitialize]
	public void Initialize()
	{
		_scripts = new MemoryFileSystem();
		_previousMount = GlobalContext.Current.FileMount;
		GlobalContext.Current.FileMount = _scripts;
		_savedBindings = KeyBindings.Write();
	}

	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current.FileMount = _previousMount;
		_scripts.Dispose();
		KeyBindings.Read( _savedBindings );
	}

	[TestMethod]
	[DataRow( "exec" )]
	[DataRow( "bind" )]
	[DataRow( "unbind" )]
	[DataRow( "unbindall" )]
	[DataRow( "binddefaults" )]
	[DataRow( "writekeybindings" )]
	[DataRow( "host_writeconfig" )]
	public void GameCannotRunProtectedCommands( string name )
	{
		using var scope = GlobalContext.GameScope();
		Assert.IsFalse( Game.IsMenu );
		Assert.IsInstanceOfType<ManagedCommand>( ConVarSystem.Find( name ) );
		var exception = Assert.ThrowsException<System.Exception>( () => ConsoleSystem.Run( name, "F10", "changed" ) );
		Assert.AreEqual( $"Can't run '{name}'", exception.Message );
		Assert.AreEqual( _savedBindings, KeyBindings.Write() );
	}

	/// <summary>
	/// Native doesn't enforce FCVAR_CHEAT, so the flag has to reach the console's sv_cheats check - otherwise typing
	/// "crash" takes the client down without cheats on. Only the flag is read here, nothing is run.
	/// </summary>
	[TestMethod]
	[DataRow( "crash" )]
	[DataRow( "crash_job" )]
	[DataRow( "crash_thread" )]
	[DataRow( "crash_error" )]
	public void NativeCheatCommandsNeedCheats( string name )
	{
		var command = ConVarSystem.Find( name );
		Assert.IsNotNull( command, name );
		Assert.IsFalse( command is ManagedCommand, $"{name} should be the native command" );
		Assert.IsTrue( command.IsConCommand, name );
		Assert.IsTrue( command.IsCheat, $"{name} is FCVAR_CHEAT natively" );
	}

	/// <summary>
	/// What the console types goes through RunSingle, and its sv_cheats check is all that stands between it and the native
	/// handler. The registered native command is swapped for a stand-in with its flags that only counts what reaches it, so
	/// the handler never runs whether the check holds or not.
	/// </summary>
	[TestMethod]
	[DataRow( "crash" )]
	[DataRow( "crash_job" )]
	[DataRow( "crash_thread" )]
	[DataRow( "crash_error" )]
	public void NativeCheatCommandsOnlyDispatchWithCheats( string name )
	{
		var native = ConVarSystem.Find( name );
		Assert.IsNotNull( native, name );
		Assert.IsFalse( native is ManagedCommand, $"{name} should be the native command" );

		var probe = new DispatchProbe( native );
		var denials = 0;
		void OnEmitted( LogEvent e )
		{
			if ( e.Message == "Cheats are not enabled on the server." ) System.Threading.Interlocked.Increment( ref denials );
		}

		var cheats = Game.CheatsEnabled;
		ConVarSystem.Members[name] = probe;
		Sandbox.Diagnostics.Logging.OnEmitted += OnEmitted;
		try
		{
			Game.CheatsEnabled = false;
			Assert.IsFalse( Game.CheatsEnabled );
			ConVarSystem.RunSingle( name );
			Assert.AreEqual( 0, probe.Runs, $"{name} was dispatched with cheats off" );
			Assert.AreEqual( 1, denials, $"{name} wasn't refused for cheats" );

			Game.CheatsEnabled = true;
			Assert.IsTrue( Game.CheatsEnabled );
			ConVarSystem.RunSingle( name );
			Assert.AreEqual( 1, probe.Runs, $"{name} should be dispatched with cheats on" );
			Assert.AreEqual( 1, denials, $"{name} was refused with cheats on" );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnEmitted -= OnEmitted;
			ConVarSystem.Members[name] = native;
			Game.CheatsEnabled = cheats;
		}
	}

	/// <summary>
	/// Takes a registered command's place with every flag RunSingle reads, and counts dispatches instead of running it.
	/// </summary>
	class DispatchProbe : Command
	{
		public int Runs { get; private set; }

		public DispatchProbe( Command command )
		{
			Name = command.Name;
			Help = command.Help;
			IsConCommand = command.IsConCommand;
			IsProtected = command.IsProtected;
			IsServer = command.IsServer;
			IsAdmin = command.IsAdmin;
			IsCheat = command.IsCheat;
		}

		public override void Run( string args ) => Runs++;
	}

	[TestMethod]
	public void OnlyExecRemainsRegistered()
	{
		Assert.IsInstanceOfType<ManagedCommand>( ConVarSystem.Find( "exec" ) );
		Assert.IsInstanceOfType<ManagedCommand>( ConVarSystem.Find( "host_writeconfig" ) );
		foreach ( var name in new[] { "execifexists", "exec_async", "exec_async_wait", "sleep", "run_perftest" } )
			Assert.IsNull( ConVarSystem.Find( name ), name );
	}

	[TestMethod]
	public void ExecPreservesNestedOrderAndQuotedSemicolons()
	{
		_scripts.WriteAllText( "cfg/parent.cfg", "bind F10 before\nexec child\nbind F11 \"after; quoted\"" );
		_scripts.WriteAllText( "cfg/child.cfg", "bind F10 child" );
		ConVarSystem.Run( "exec parent MOD" );
		Assert.AreEqual( "child", KeyBindings.GetBinding( ButtonCode.KEY_F10 ) );
		Assert.AreEqual( "after; quoted", KeyBindings.GetBinding( ButtonCode.KEY_F11 ) );
	}

	[TestMethod]
	public void RecursiveScriptsStopAndSubsequentExecStillWorks()
	{
		_scripts.WriteAllText( "cfg/recursive.cfg", "exec recursive\nbind F10 resumed" );
		ConVarSystem.Run( "exec recursive" );
		Assert.AreEqual( "resumed", KeyBindings.GetBinding( ButtonCode.KEY_F10 ) );

		_scripts.WriteAllText( "cfg/recursive.cfg", "bind F10 recovered" );
		ConVarSystem.Run( "exec recursive" );
		Assert.AreEqual( "recovered", KeyBindings.GetBinding( ButtonCode.KEY_F10 ) );
	}
}
