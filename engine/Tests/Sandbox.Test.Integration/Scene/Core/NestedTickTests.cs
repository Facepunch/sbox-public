using System;
using System.Collections.Generic;
using System.Reflection;
using Sandbox.Internal;
using Sandbox.Network;
using Sandbox.UI;
using Sandbox.Volumes;

namespace SceneTests.Core;

/// <summary>
/// A 3D skybox, a scene panel or a bitmap of an object ticks a scene of its own inside the game's frame. The player and
/// the network session belong to the game's scene, so those ticks leave them alone.
/// </summary>
[TestClass]
[DoNotParallelize]
public class NestedTickTests
{
	public enum Shown
	{
		Skybox,
		Panel,
		PanelWithGivenScene,
		Bitmap
	}

	TypeLibrary previousTypeLibrary;
	InputSettings previousInputSettings;
	SceneFile skyboxFile;
	Scene game;
	Scene given;
	ScenePanel panel;

	[TestInitialize]
	public void Initialize()
	{
		previousTypeLibrary = Game.TypeLibrary;
		previousInputSettings = Input.InputSettings;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
		game = new Scene();
	}

	[TestCleanup]
	public void Cleanup()
	{
		panel?.Delete( true );
		given?.Destroy();
		game?.Destroy();
		if ( skyboxFile is not null ) Game.Resources.Unregister( skyboxFile );
		Input.InputSettings = previousInputSettings;
		Game.TypeLibrary = previousTypeLibrary;
	}

	/// <summary>
	/// Show a scene in the game's frame. The result ticks it through at least one fixed update, while the game takes none.
	/// </summary>
	Action Show( Shown how )
	{
		if ( how == Shown.Skybox )
		{
			var source = Scene.CreateEditorScene();
			using ( source.Push() )
			{
				source.CreateObject();
				skyboxFile = source.CreateSceneFile();
			}
			source.Destroy();

			var skybox = game.CreateObject().AddComponent<Skybox3D>( false );
			skybox.SkyboxScene = skyboxFile;
			skybox.Enabled = true;

			var content = (Scene)typeof( Skybox3D ).GetField( "skyboxScene", BindingFlags.Instance | BindingFlags.NonPublic ).GetValue( skybox );
			Assert.IsTrue( content.IsValid() );

			return () =>
			{
				content.UpdateTime( 0.1 );
				game.GameTick( 0 );
			};
		}

		if ( how == Shown.Bitmap )
		{
			var thing = game.CreateObject();
			return () =>
			{
				using var bitmap = new Bitmap( 16, 16 );
				SceneUtility.RenderGameObjectToBitmap( thing, bitmap );
			};
		}

		panel = new ScenePanel();
		if ( how == Shown.PanelWithGivenScene )
			panel.RenderScene = given = new Scene();

		return () =>
		{
			panel.RenderScene.UpdateTime( 0.1 );
			panel.Tick();
		};
	}

	/// <summary>
	/// The host aims with, and culls by, the player's camera. Not by one in a scene the player is only shown.
	/// </summary>
	[TestMethod]
	[DataRow( Shown.Skybox )]
	[DataRow( Shown.Panel )]
	[DataRow( Shown.PanelWithGivenScene )]
	[DataRow( Shown.Bitmap )]
	public void OnlyTheGameSendsClientTicks( Shown how )
	{
		using var scope = game.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();

		var camera = game.CreateObject().AddComponent<CameraComponent>();
		camera.WorldPosition = Vector3.Up * 64;
		camera.WorldRotation = Rotation.FromYaw( 90 );

		var tick = Show( how );
		int Sent() => peers.Host.Messages.Count( x => x.Type == InternalMessageType.ClientTick );

		game._nextNetworkUpdate = double.PositiveInfinity;
		tick();
		Assert.AreEqual( 0, Sent(), "A scene the player is only shown sent a client tick" );

		game._nextNetworkUpdate = double.NegativeInfinity;
		game.GameTick();
		Assert.AreEqual( 1, Sent() );

		peers.BecomeHost();
		peers.Host.ProcessMessages( InternalMessageType.ClientTick, x => Networking.System.OnReceiveClientTick( x, peers.Client ) );
		Assert.AreEqual( Vector3.Up * 64, peers.Client.VisibilityOrigins[0] );
		Assert.AreEqual( Rotation.FromYaw( 90 ).Angles(), peers.Client.AimAngles );
	}

	// The game code generator normally adds the interface
	public sealed class PressCounter : Component, IFixedUpdateSubscriber
	{
		public Connection Player;
		public int Presses;

		protected override void OnFixedUpdate()
		{
			if ( Player.Pressed( "Jump" ) ) Presses++;
		}
	}

	/// <summary>
	/// A player's press waits on the host for the game's next fixed update, whatever else takes one before it.
	/// </summary>
	[TestMethod]
	[DataRow( Shown.Skybox )]
	[DataRow( Shown.Panel )]
	[DataRow( Shown.PanelWithGivenScene )]
	[DataRow( Shown.Bitmap )]
	public void TheGamesFixedUpdateGetsThePress( Shown how )
	{
		using var scope = game.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();

		Input.InputSettings = new InputSettings();
		Input.InputSettings.InitDefault();

		var counter = game.CreateObject().AddComponent<PressCounter>();
		counter.Player = peers.Client;

		var tick = Show( how );
		peers.Client.Input.ApplyUserCommand( new UserCommand( 1 ) { Actions = 1UL << Input.GetActionIndex( "Jump" ) } );

		tick();
		Assert.AreEqual( 0, counter.Presses, "The game wasn't meant to take a fixed update yet" );

		game.GameTick( 0.1 );
		Assert.AreEqual( 1, counter.Presses, "The press was gone before the game's fixed update" );
	}

	/// <summary>
	/// Waits started in the game's frame are for the game's next one, a panel's too.
	/// </summary>
	[TestMethod]
	[DataRow( Shown.Skybox )]
	[DataRow( Shown.Panel )]
	[DataRow( Shown.PanelWithGivenScene )]
	[DataRow( Shown.Bitmap )]
	public void WaitsAreForTheGamesFrames( Shown how )
	{
		using var scope = game.Push();
		var tick = Show( how );
		game.GameTick( 0.1 );

		var ui = new Panel();
		var wait = game.CreateObject().Task.FixedUpdate();
		var uiWait = ui.Task.FixedUpdate();

		tick();
		Assert.IsFalse( wait.IsCompleted, "Resumed by another scene's fixed update" );
		Assert.IsFalse( uiWait.IsCompleted, "A panel's wait was resumed by another scene's fixed update" );

		game.GameTick( 0.1 );
		Assert.IsTrue( wait.IsCompletedSuccessfully );
		Assert.IsTrue( uiWait.IsCompletedSuccessfully );
		ui.Delete( true );
	}

	/// <summary>
	/// A global DSP volume replaces the room reverb of its own scene, also when another scene without one ticks after it.
	/// </summary>
	[TestMethod]
	[DataRow( Shown.Panel )]
	[DataRow( Shown.PanelWithGivenScene )]
	[DataRow( Shown.Bitmap )]
	public void TheGamesDspVolumeStaysActive( Shown how )
	{
		using var scope = game.Push();
		var volume = game.CreateObject().AddComponent<DspVolume>();
		volume.Dsp = "water.small";
		volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };

		var tick = Show( how );
		game.GameTick( 0.1 );
		Assert.IsTrue( DspVolumeGameSystem.Get( game ).IsActive );

		tick();
		Assert.IsTrue( DspVolumeGameSystem.Get( game ).IsActive, "A scene without a volume turned the game's off" );
	}

	/// <summary>
	/// Editor scenes have frames too: waits started in one resume with its own, and it doesn't resume anyone else's.
	/// </summary>
	[TestMethod]
	public void EditorWaitsResumeWithTheEditor()
	{
		var editor = Scene.CreateEditorScene();

		try
		{
			using ( game.Push() ) game.GameTick( 0.1 );
			var gameFrame = game.Task.Frame();

			using var scope = editor.Push();
			var waiter = editor.CreateObject();
			var resumed = new List<string>();

			async System.Threading.Tasks.Task Run()
			{
				for ( int i = 0; i < 3; i++ )
				{
					await waiter.Task.Frame();
					Assert.AreEqual( editor, Game.ActiveScene );
					resumed.Add( "frame" );
					await waiter.Task.FrameEnd();
					resumed.Add( "end" );
				}
			}

			var run = Run();
			for ( int i = 0; i < 3; i++ )
			{
				Assert.AreEqual( i * 2, resumed.Count );
				editor.EditorTick( i, 0.01f );
			}

			Assert.IsTrue( run.IsCompletedSuccessfully );
			CollectionAssert.AreEqual( new[] { "frame", "end", "frame", "end", "frame", "end" }, resumed );
			Assert.IsFalse( gameFrame.IsCompleted, "The editor's tick resumed the game's wait" );
		}
		finally
		{
			editor.Destroy();
		}
	}
}
