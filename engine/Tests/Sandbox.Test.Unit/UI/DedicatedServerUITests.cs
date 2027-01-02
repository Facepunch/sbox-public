using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class DedicatedServerUITests
{
	sealed class StubGameInstanceDll : IGameInstanceDll
	{
		public int SimulateUICount { get; private set; }

		public void Bootstrap() { }
		public Task Initialize() => Task.CompletedTask;
		public void Tick() { }
		public void Exiting() { }
		public void OnRender( SwapChainHandle_t swapChain ) { }
		public void FinishLoadingAssemblies() { }
		public TypeLibrary TypeLibrary => null;
		public void OnProjectConfigChanged( Package package ) { }
		public void ClosePopups( object panelClickedOn ) { }
		public void SimulateUI() => SimulateUICount++;
		public Task<bool> LoadGamePackageAsync( string ident, GameLoadingFlags flags, CancellationToken ct, bool solo = false ) => Task.FromResult( false );
		public ScenePushScope PushScope() => default;
		public bool EditorPlay() => false;
		public GameNetworkSystem CreateGameNetworking( NetworkSystem system ) => null;
		public Task<GameNetworkSystem> CreateGameNetworkingAsync( NetworkSystem system ) => Task.FromResult<GameNetworkSystem>( null );
		public void InstallNetworkTables( NetworkSystem system ) { }
		public Task<bool> LoadNetworkTables( NetworkSystem system ) => Task.FromResult( false );
		public void Disconnect( string message = null ) { }
		public void CloseGame() { }
		public void ResetSceneListenerMetrics() { }
		public object GetSceneListenerMetrics() => null;
		public bool TryGetReplicatedVarValue( string name, out string value )
		{
			value = null;
			return false;
		}
	}

	[TestMethod]
	public void ScreenPanelAndWorldPanelImplementDontExecuteOnServer()
	{
		Assert.IsTrue( typeof( Component.DontExecuteOnServer ).IsAssignableFrom( typeof( ScreenPanel ) ),
			"ScreenPanel should implement Component.DontExecuteOnServer to match PanelComponent." );
		Assert.IsTrue( typeof( Component.DontExecuteOnServer ).IsAssignableFrom( typeof( Sandbox.WorldPanel ) ),
			"WorldPanel should implement Component.DontExecuteOnServer to match PanelComponent." );
	}

	[TestMethod]
	public void EngineLoopSimulateUISkipsOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		var mainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.Static | BindingFlags.NonPublic );
		Assert.IsNotNull( dedicatedProp );
		Assert.IsNotNull( mainThreadField );

		var previousDedicated = Application.IsDedicatedServer;
		var previousGameDll = IGameInstanceDll.Current;
		var previousMenuDll = IMenuDll.Current;
		var previousIsMainThread = ThreadSafe.IsMainThread;

		var stub = new StubGameInstanceDll();

		try
		{
			ThreadSafe.MarkMainThread();
			IGameInstanceDll.Current = stub;
			IMenuDll.Current = null;

			dedicatedProp.SetValue( null, true );
			EngineLoop.SimulateUI();
			Assert.AreEqual( 0, stub.SimulateUICount, "EngineLoop.SimulateUI must not simulate game UI on dedicated servers." );

			dedicatedProp.SetValue( null, false );
			EngineLoop.SimulateUI();
			Assert.AreEqual( 1, stub.SimulateUICount, "EngineLoop.SimulateUI must still simulate game UI on non-dedicated processes." );
		}
		finally
		{
			dedicatedProp.SetValue( null, previousDedicated );
			IGameInstanceDll.Current = previousGameDll;
			IMenuDll.Current = previousMenuDll;
			mainThreadField.SetValue( null, previousIsMainThread );
		}
	}
}
