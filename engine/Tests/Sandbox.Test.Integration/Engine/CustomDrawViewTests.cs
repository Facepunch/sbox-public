using NativeEngine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A game custom object's recordings are kept per view of a camera (<see cref="GameDrawExtract"/>): a reflection drawn with the
/// camera replays its own recording, not the camera's; a view nothing recorded for draws nothing and counts a miss, unless the
/// object's drawing is view-independent. And the dev tools don't change which thread draws the frame.
/// </summary>
[TestClass, DoNotParallelize]
public class CustomDrawViewTests
{
	sealed class ViewDependent( SceneWorld world ) : SceneCustomObject( world )
	{
		public Material Material;
		public readonly Vertex[] Vertices = new Vertex[3];

		// One draw in a narrow view (a reflection's half-size target), two in a wide one
		public override void RenderSceneObject()
		{
			var draws = Graphics.Viewport.Width > 40 ? 2 : 1;
			for ( int i = 0; i < draws; i++ ) Graphics.Draw( Vertices.AsSpan(), 3, Material );
		}
	}

	// Draw the object as a frame draws it in a view of camera: its drawing run (inline), or its recording replayed (on the
	// render thread), into a recording that shows what was drawn
	static int DrawIn( SceneCustomObject custom, RenderAttributes camera, int viewHash, int width, bool onRenderThread, float x = -100 )
	{
		var into = new DrawRecording();
		var backend = new RecordingRenderBackend();
		using var view = new RecordingFrameView { Into = into, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1, PostProcessEnabled = true } };
		view.Frustum.InitCamera( new Vector3( x, 0, 0 ), Angles.Zero, 1, 1000, 90, 1 );
		backend.Begin( into, new RenderViewport( new Rect( 0, 0, width, width ), 0, 1 ) );
		RenderSync.MarkRenderThread( onRenderThread );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, into, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
			using var drawing = GameDrawExtract.DrawingFor( camera, viewHash, overlay: false );
			custom.RenderInternal();
		}
		finally
		{
			RenderSync.MarkRenderThread( false );
			backend.End();
		}

		return into.Count;
	}

	[TestMethod]
	public void EachViewOfACameraReplaysItsOwnRecording()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new ViewDependent( world ) { Material = Material.Load( "materials/dev/primary_white.vmat" ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;

			using var camera = new SceneCamera( "views" ) { World = world, Position = new Vector3( -100, 0, 0 ) };
			var cameras = new List<SceneCamera> { camera };
			var key = camera.Attributes;
			var main = camera.MainView.ViewHash;
			const int reflection = 0x7e1f;
			const int unseen = 0x5ee;

			// New: drawn on the main thread, which teaches the extract the camera's view and its reflection
			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( "a new custom object", GameDrawExtract.NotCovered );
			GameDrawExtract.Learning( true );
			try
			{
				Assert.AreEqual( 2, DrawIn( custom, key, main, 64, false ) );
				Assert.AreEqual( 1, DrawIn( custom, key, reflection, 32, false ) );
			}
			finally
			{
				GameDrawExtract.Learning( false );
			}

			// Recorded for both, then drawn on the render thread
			GameDrawExtract.Extract( cameras, record: true );
			Assert.IsNull( GameDrawExtract.NotCovered );
			var misses = GameDrawExtract.Misses;
			Assert.AreEqual( 2, DrawIn( custom, key, main, 64, true ), "the camera's view replays its recording" );
			Assert.AreEqual( 1, DrawIn( custom, key, reflection, 32, true ), "the reflection replays its own, not the camera's" );
			Assert.AreEqual( misses, GameDrawExtract.Misses );

			// A view of the camera nothing recorded for draws nothing, and says so
			Assert.AreEqual( 0, DrawIn( custom, key, unseen, 64, true ), "no other view's recording for a view-dependent drawing" );
			Assert.AreEqual( misses + 1, GameDrawExtract.Misses );

			// Recorded from the next extract
			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( 2, DrawIn( custom, key, unseen, 64, true ), "recorded for it after it asked" );

			// A view-independent drawing may replay another view's recording meanwhile
			custom.ViewIndependent = true;
			Assert.IsTrue( DrawIn( custom, key, 0x0dd, 64, true ) > 0, "a view-independent drawing replays another view's" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	sealed class FacesTheCamera( SceneWorld world ) : SceneCustomObject( world )
	{
		public Material Material;
		public readonly Vertex[] Vertices = new Vertex[3];

		// A billboard's choice: one draw seen from the camera's side of the mirror (x > 0), two from the other
		public override void RenderSceneObject()
		{
			var draws = Graphics.CameraPosition.x > 0 ? 1 : 2;
			for ( int i = 0; i < draws; i++ ) Graphics.Draw( Vertices.AsSpan(), 3, Material );
		}
	}

	/// <summary>
	/// A camera and its mirror, the same size: the reflection's recording is made from the reflection's camera, so a drawing
	/// that faces the camera faces the mirrored one there.
	/// </summary>
	[TestMethod]
	public void AReflectionIsRecordedFromItsOwnCamera()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new FacesTheCamera( world ) { Material = Material.Load( "materials/dev/primary_white.vmat" ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;

			using var camera = new SceneCamera( "mirror" ) { World = world, Position = new Vector3( 100, 0, 0 ) };
			var cameras = new List<SceneCamera> { camera };
			var key = camera.Attributes;
			var main = camera.MainView.ViewHash;
			const int reflection = 0x7e1f;

			GameDrawExtract.Extract( cameras, record: true );
			GameDrawExtract.Learning( true );
			try
			{
				Assert.AreEqual( 1, DrawIn( custom, key, main, 64, false, x: 100 ) );
				Assert.AreEqual( 2, DrawIn( custom, key, reflection, 64, false, x: -100 ) );
			}
			finally
			{
				GameDrawExtract.Learning( false );
			}

			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( 1, DrawIn( custom, key, main, 64, true, x: 100 ), "the camera's view, from the camera" );
			Assert.AreEqual( 2, DrawIn( custom, key, reflection, 64, true, x: -100 ), "the reflection, from the mirrored camera" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>
	/// A 3D skybox's view takes its camera's host and a view of its own: a game custom object drawn there has a camera to be
	/// recorded for (before, its key was null and it missed every frame), and isn't the camera's own view.
	/// </summary>
	[TestMethod]
	public void ASkyboxViewIsItsCamerasOwnView()
	{
		using var camera = new SceneCamera( "skybox host" );
		var main = new Borealis.RenderView { HostView = camera.Attributes, HostViewHash = camera.MainView.ViewHash };
		var sky = new Borealis.RenderView();
		Borealis.RenderSystem.FillSkyboxView( sky, main, new Borealis.Skybox3D( new Borealis.RenderWorld() ) { Scale = 16 } );
		Assert.AreSame( camera.Attributes, sky.HostView, "the camera's" );
		Assert.AreNotEqual( main.HostViewHash, sky.HostViewHash, "a view of its own" );
		Assert.AreNotEqual( 0, sky.HostViewHash );

		// Asked for there on the render thread: missed once, recorded by the next extract, then replayed without misses
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new ViewDependent( world ) { Material = Material.Load( "materials/dev/primary_white.vmat" ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;
			using var drawn = new SceneCamera( "skybox camera" ) { World = world, Position = new Vector3( -100, 0, 0 ) };
			var cameras = new List<SceneCamera> { drawn };
			for ( int i = 0; i < 3; i++ ) GameDrawExtract.Extract( cameras, record: true );

			var misses = GameDrawExtract.Misses;
			var skyHash = HashCode.Combine( drawn.MainView.ViewHash, Borealis.RenderSystem.SkyboxViewHash );
			DrawIn( custom, drawn.Attributes, skyHash, 64, true );
			Assert.AreEqual( misses + 1, GameDrawExtract.Misses, "missed the first time" );
			for ( int i = 0; i < 3; i++ )
			{
				GameDrawExtract.Extract( cameras, record: true );
				Assert.AreEqual( 2, DrawIn( custom, drawn.Attributes, skyHash, 64, true ), "replayed" );
			}

			Assert.AreEqual( misses + 1, GameDrawExtract.Misses, "and missed no more" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>
	/// Through the bridge: two captures of one camera with the default view hash into targets of different sizes, and the six
	/// faces of a cube capture, each learn and replay a recording of their own, with no miss or fallback once recorded.
	/// </summary>
	[TestMethod]
	public void CapturesAndCubeFacesEachHaveTheirOwnRecording()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new ViewDependent( world ) { Material = Material.Load( "materials/dev/primary_white.vmat" ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;
			custom.Flags.CastShadows = false;

			using var camera = new SceneCamera( "captures" ) { World = world, Position = new Vector3( -100, 0, 0 ), BackgroundColor = Color.Black };
			using var wide = Texture.CreateRenderTarget().WithSize( 64, 64 ).WithFormat( ImageFormat.RGBA8888 ).Create( "wide capture" );
			using var narrow = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create( "narrow capture" );
			using var cube = Texture.CreateCube( 32, 32, ImageFormat.RGBA16161616F ).AsRenderTarget().WithUAVBinding().WithMips( 6 ).Finish();
			var cameras = new List<SceneCamera> { camera };

			void Draw()
			{
				camera.RenderToTexture( wide, null, default, out _ );
				camera.RenderToTexture( narrow, null, default, out _ );
				camera.RenderToCubeTexture( cube );
			}

			GameDrawExtract.Extract( cameras, record: true );
			GameDrawExtract.Learning( true );
			try
			{
				Draw();
			}
			finally
			{
				GameDrawExtract.Learning( false );
			}

			var opaque = custom.DrawSlots.List.FindAll( s => s.Layer == SceneLayerType.Opaque && s.ViewKnown );
			var captures = opaque.FindAll( s => s.CubeFace < 0 );
			var faces = opaque.FindAll( s => s.CubeFace >= 0 );
			Assert.AreEqual( 2, captures.Count, "one slot for each capture target" );
			Assert.AreNotEqual( captures[0].Instance, captures[1].Instance );
			Assert.AreEqual( 6, faces.Count, "one for each cube face" );
			Assert.AreEqual( 6, new HashSet<int>( faces.ConvertAll( s => s.CubeFace ) ).Count );

			for ( int frame = 0; frame < 3; frame++ )
			{
				GameDrawExtract.Extract( cameras, record: true );
				var misses = GameDrawExtract.Misses;
				var fallbacks = GameDrawExtract.Fallbacks;
				var replays = GameDrawExtract.Replays;
				RenderSync.MarkRenderThread( true );
				try
				{
					Draw();
				}
				finally
				{
					RenderSync.MarkRenderThread( false );
				}

				Assert.AreEqual( misses, GameDrawExtract.Misses, "no view missed" );
				Assert.AreEqual( fallbacks, GameDrawExtract.Fallbacks, "none replayed another view's" );
				Assert.IsTrue( GameDrawExtract.Replays >= replays + 8, $"each view replayed its own ({GameDrawExtract.Replays - replays})" );
			}

			// A slot predicted from the flags for the camera's own view would be recorded every extract and never replayed: the
			// captures' slots are that view
			Assert.IsFalse( custom.DrawSlots.List.Exists( s => !s.ViewKnown ), "nothing predicted beside the slots the captures learned" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>
	/// A miss said for a game's custom object type doesn't keep the type's assembly alive: a game's collectible assembly
	/// unloads after leaving the game.
	/// </summary>
	[TestMethod]
	public void ASaidMissKeepsNoGameAssemblyAlive()
	{
		ThreadSafe.MarkMainThread();
		var assembly = MissAndForget();
		for ( int i = 0; i < 20 && assembly.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( assembly.IsAlive, "the game's type, and its assembly, were collected" );
	}

	// A custom object of a type in a collectible assembly, as a game's is, missed once; only a weak reference to its type
	// comes back, which lives as long as the assembly does
	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference MissAndForget()
	{
		var builder = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "MissedGame" ), AssemblyBuilderAccess.RunAndCollect );
		var module = builder.DefineDynamicModule( "MissedGame" );
		var type = module.DefineType( "MissedGame.Effect", TypeAttributes.Public | TypeAttributes.Class, typeof( SceneCustomObject ) );
		var ctor = type.DefineConstructor( MethodAttributes.Public, CallingConventions.Standard, [typeof( SceneWorld )] );
		var il = ctor.GetILGenerator();
		il.Emit( OpCodes.Ldarg_0 );
		il.Emit( OpCodes.Ldarg_1 );
		il.Emit( OpCodes.Call, typeof( SceneCustomObject ).GetConstructor( [typeof( SceneWorld )] ) );
		il.Emit( OpCodes.Ret );
		var made = type.CreateType();

		var world = new SceneWorld();
		var custom = (SceneCustomObject)Activator.CreateInstance( made, world );
		GameDrawExtract.Missed( custom );
		custom.Delete();
		world.Delete();
		return new WeakReference( made );
	}

	/// <summary>
	/// Closing the docked dev tools while the render thread draws a frame (which draws the dock in its overlay): the dock's
	/// surface lives until that frame is drawn, and only then goes.
	/// </summary>
	[TestMethod]
	public void ClosingTheDockWaitsForTheFrameDrawingIt()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		var devTools = typeof( Sandbox.Diagnostics.DevTools );
		var dock = devTools.GetField( "_dockSurface", BindingFlags.Static | BindingFlags.NonPublic );
		var close = devTools.GetMethod( "CloseGameDock", BindingFlags.Static | BindingFlags.NonPublic );
		using var surface = new Sandbox.UI.UISurface();
		try
		{
			dock.SetValue( null, surface );

			// A frame handed over, drawn for half a second
			borealis.DrawingForTests( true );
			var disposedWhileDrawing = false;
			using var release = new Timer( _ =>
			{
				disposedWhileDrawing = surface.IsDisposed;
				borealis.DrawingForTests( false );
			}, null, 500, Timeout.Infinite );

			var timer = Stopwatch.StartNew();
			close.Invoke( null, null );
			var took = timer.ElapsedMilliseconds;

			Assert.IsFalse( Volatile.Read( ref disposedWhileDrawing ), "the surface lived while the frame drew it" );
			Assert.IsTrue( surface.IsDisposed, "and went once it was drawn" );
			Assert.IsTrue( took >= 400, $"closing waited for the frame ({took} ms)" );
			Assert.IsNull( dock.GetValue( null ) );
		}
		finally
		{
			borealis.DrawingForTests( false );
			dock.SetValue( null, null );
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>Opening the dev tools leaves the frame on the render thread: inspecting an effect runs the path players run.</summary>
	[TestMethod]
	public void DevToolsDontMoveTheFrameToTheMainThread()
	{
		if ( !BorealisVulkanFrameThread.Draws ) Assert.Inconclusive( "the render thread is off in this process" );

		var isOpen = typeof( Sandbox.Diagnostics.DevTools ).GetProperty( "IsOpen", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
		var was = (bool)isOpen.GetValue( null );
		try
		{
			isOpen.SetValue( null, true );
			Assert.IsNull( Sandbox.Engine.GameWindow.DrawsHereAnyway(), "the dev tools don't draw the frame on the main thread" );
		}
		finally
		{
			isOpen.SetValue( null, was );
		}
	}
}
