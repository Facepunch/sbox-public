using Sandbox.Diagnostics;
using Sandbox.Internal;
using System.Collections.Generic;

namespace ScriptingTests;

/// <summary>
/// Scene event exposed by the test game to script components.
/// </summary>
public interface IHotloadStep
{
	/// <summary>
	/// Advances the listener once.
	/// </summary>
	void Step();
}

public partial class ScriptLoadingTests
{
	/// <summary>
	/// The scene index and the callback registered by Listen must keep reaching live script state
	/// after a C# package forces separately loaded scripts to be rebuilt together.
	/// </summary>
	[TestMethod]
	[DataRow( "plain event" )]
	[DataRow( "generic event" )]
	[DataRow( "post process event" )]
	[DataRow( "system" )]
	public void PackageHotloadKeepsDispatching( string path )
	{
		var isEvent = path != "system";
		Game.TypeLibrary.AddTypes( [typeof( IHotloadStep )], true );
		var original = EmitNativeScriptBase( 1, portable: true, genericParent: path == "generic event", postProcess: path == "post process event" );
		using var enroller = EnrollNativeScriptBase( original );
		Assert.IsTrue( Game.Scripting.LoadFile( "anchor.csx", "class Dependency : NativeScriptBase { }" ).Success );
		var loaded = Game.Scripting.LoadFile( "events.csx", """
			int calls = 10;
			int NextCall() { return ++calls; }
			class StepListener : NativeScriptBase, IHotloadStep
			{
				public int Last;
				public void Step() { Last = NextCall() + NativeGeneration(); }
			}
			class TickListener : GameObjectSystem
			{
				public int Last;
				public int Captured;
				public TickListener( Scene scene ) : base( scene )
				{
					Listen( GameObjectSystem.Stage.StartUpdate, 0, Tick, "TickListener" );
					int offset = 40;
					Listen( GameObjectSystem.Stage.StartUpdate, 1, () => { Captured = ++offset; }, "CapturedTick" );
				}
				void Tick() { Last = NextCall(); }
			}
			""" );

		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.AreEqual( 0, Game.Scripting.Diagnostics.Count, string.Join( "\n", Game.Scripting.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		var listener = scene.CreateObject().Components.Create( Game.TypeLibrary.GetType( "StepListener" ) );
		var system = scene.GetSystemByType( Game.TypeLibrary.GetType( "TickListener" ) );
		reloadRoots = [listener, system];

		int Read( string field = "Last" )
		{
			var target = reloadRoots[isEvent ? 0 : 1];
			return (int)target.GetType().GetField( field ).GetValue( target );
		}

		void Dispatch()
		{
			if ( isEvent )
			{
				scene.RunEvent<IHotloadStep>( x => x.Step() );
			}
			else
			{
				scene.GameTick();
			}
		}

		Dispatch();
		Dispatch();
		Assert.AreEqual( isEvent ? 13 : 12, Read() );
		if ( !isEvent )
			Assert.AreEqual( 42, Read( "Captured" ) );

		var replacement = EmitNativeScriptBase( 2, portable: true, genericParent: path == "generic event", postProcess: path == "post process event" );
		var previousFastHotload = HotloadManager.hotload_fast;
		try
		{
			HotloadManager.hotload_fast = false;
			scriptPackageLoader.AddAssembly( new LoadedAssembly
			{
				Name = replacement.Assembly.GetName().Name,
				Version = replacement.Assembly.GetName().Version,
				Assembly = replacement.Assembly
			} );
			scriptPackageLoader.Tick();
		}
		finally
		{
			HotloadManager.hotload_fast = previousFastHotload;
		}

		Assert.AreSame( replacement, reloadRoots[0].GetType().BaseType );
		Assert.AreEqual( isEvent ? 13 : 12, Read() );

		// Both dispatchers catch script exceptions. Preserve the original stack on failure.
		var errors = new List<string>();
		void OnMessage( LogEvent entry )
		{
			if ( entry.Exception is not null )
				errors.Add( entry.Exception.ToString() );
		}

		Logging.PushQueuedMessages();
		Logging.OnMessage += OnMessage;
		try
		{
			Dispatch();
			Dispatch();
			Logging.PushQueuedMessages();
		}
		finally
		{
			Logging.OnMessage -= OnMessage;
		}

		Assert.AreEqual( isEvent ? 16 : 14, Read(), string.Join( "\n", errors ) );
		if ( !isEvent )
			Assert.AreEqual( 44, Read( "Captured" ), string.Join( "\n", errors ) );

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
	}
}
