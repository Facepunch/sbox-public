using NativeEngine;
using Sandbox.Rendering;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace EngineTests;

/// <summary>
/// A game's own custom objects recorded in the extract on the main thread and replayed where the frame draws them
/// (<see cref="GameDrawExtract"/>, docs/reference/borealis-render-thread.md): the render thread runs no game code, and a
/// replay draws what the drawing would have drawn.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GameDrawExtractTests
{
	/// <summary>A custom object of the game's own type: it counts its drawings and what it was asked to draw in.</summary>
	sealed class DrawnByTheGame( SceneWorld world ) : SceneCustomObject( world )
	{
		public int Calls;
		public Action Draw;

		public override void RenderSceneObject()
		{
			Calls++;
			Draw?.Invoke();
		}
	}

	// Run draw as a game's drawing recorded into recording, as the extract runs it
	static void Record( DrawRecording recording, Action draw, SceneLayerType layer = SceneLayerType.Opaque )
	{
		var backend = new RecordingRenderBackend();
		using var view = new RecordingFrameView { Into = recording, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1, PostProcessEnabled = true } };
		view.Frustum.InitCamera( Vector3.Zero, Angles.Zero, 1, 1000, 90, 1 );
		backend.Begin( recording, new RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, recording, layer, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
			draw();
		}
		finally
		{
			backend.End();
		}
	}

	/// <summary>
	/// What a recorded drawing passes is kept as it was at each call: its vertices copied, and an attribute set it changes
	/// between two draws seen as each draw saw it, though the game changes both after. The replay (here into a second
	/// recording, which shows what it was given) draws with those.
	/// </summary>
	[TestMethod]
	public void RecordedDrawsKeepWhatEachCallWasGiven()
	{
		ThreadSafe.MarkMainThread();
		var material = Material.Load( "materials/dev/primary_white.vmat" );
		Assert.IsNotNull( material );

		var vertices = new Vertex[3];
		vertices[0].Position = new Vector3( 1, 2, 3 );
		var attributes = RenderAttributes.CreateManaged();

		var recording = new DrawRecording();
		Record( recording, () =>
		{
			attributes.Set( "Tint", 1f );
			Graphics.Draw( vertices.AsSpan(), 3, material, attributes );
			attributes.Set( "Tint", 2f );
			Graphics.Draw( vertices.AsSpan(), 3, material, attributes );
			Graphics.Attributes.Set( "Own", 5f );
			Graphics.Draw( vertices.AsSpan(), 3, material );
			Graphics.Viewport = new Rect( 0, 0, 32, 32 );
		} );

		// The game goes on changing what it drew with
		vertices[0].Position = new Vector3( 9, 9, 9 );
		attributes.Set( "Tint", 3f );
		Assert.AreEqual( 4, recording.Count, "three draws and a viewport" );

		var replayed = new DrawRecording();
		Record( replayed, recording.Replay );
		var entries = replayed.Entries;
		Assert.AreEqual( 4, entries.Length );
		Assert.AreEqual( DrawRecording.Op.DrawVertices, entries[0].Op );

		var first = MemoryMarshal.Read<Vertex>( replayed.Bytes( entries[0].I1, Marshal.SizeOf<Vertex>() ) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), first.Position, "the vertices as they were drawn" );
		Assert.AreEqual( 1f, entries[0].Attributes.GetFloat( "Tint" ), "the first draw's attributes" );
		Assert.AreEqual( 2f, entries[1].Attributes.GetFloat( "Tint" ), "the second draw's" );
		Assert.AreEqual( 5f, entries[2].Attributes.GetFloat( "Own" ), "the block's attributes, which the game set" );
		Assert.AreEqual( DrawRecording.Op.ViewportRect, entries[3].Op );
		Assert.AreEqual( 32f, entries[3].Rect.Width );

		recording.Clear();
		replayed.Clear();
		Assert.AreEqual( 0, recording.Count );
	}

	/// <summary>
	/// A recorded drawing's texture copies between real volume textures are checked where the game calls them: each public
	/// <see cref="Graphics.CopyTexture(Texture, Texture)"/> overload throws at the call for mips that differ in depth alone,
	/// and records nothing (the replay would have thrown at the device and skipped the rest of the recording); a copy of
	/// mip 0 of a 4x4x4 volume into mip 1 of an 8x8x8 one, the same extent, is recorded.
	/// </summary>
	[TestMethod]
	public void RecordedVolumeCopiesCheckTheirDepthsAtTheCall()
	{
		ThreadSafe.MarkMainThread();
		using var small = Texture.CreateVolume( 4, 4, 4 ).WithName( "test volume 4x4x4" ).Finish();
		using var big = Texture.CreateVolume( 8, 8, 8 ).WithMips( 2 ).WithName( "test volume 8x8x8" ).Finish();
		using var shallow = Texture.CreateVolume( 4, 4, 2 ).WithName( "test volume 4x4x2" ).Finish();
		using var half = Texture.CreateVolume( 8, 8, 4 ).WithName( "test volume 8x8x4" ).Finish();

		var recording = new DrawRecording();
		Record( recording, () =>
		{
			Assert.ThrowsException<ArgumentException>( () => Graphics.CopyTexture( big, half ), "8x8x8 into 8x8x4" );
			Assert.ThrowsException<ArgumentException>( () => Graphics.CopyTexture( shallow, big, 0, 0, 1, 0 ), "4x4x2 into mip 1 of 8x8x8" );
#pragma warning disable CS0618 // the obsolete overload goes through the same checks
			Assert.ThrowsException<ArgumentException>( () => Graphics.CopyTexture( shallow, big, 0, 0, 1, 1, 0, 1 ), "the obsolete overload" );
#pragma warning restore CS0618
		} );
		Assert.AreEqual( 0, recording.Count, "a refused copy records nothing" );

		Record( recording, () => Graphics.CopyTexture( small, big, 0, 0, 1, 0 ) );
		Assert.AreEqual( 1, recording.Count, "the copy of matching extents is recorded" );
		Assert.AreEqual( DrawRecording.Op.CopyTexture, recording.Entries[0].Op );
		Assert.AreEqual( 1, recording.Entries[0].I2, "into mip 1" );
		recording.Clear();
	}

	/// <summary>
	/// A pooled target a recorded drawing takes and gives back stays the drawing's until the recording is let go (the
	/// replay draws into it later): the pool doesn't lend it to anyone else meanwhile.
	/// </summary>
	[TestMethod]
	public void TargetsGivenBackWhileRecordedStayUntilTheReplay()
	{
		ThreadSafe.MarkMainThread();
		var recording = new DrawRecording();
		RenderTarget taken = null;
		Record( recording, () =>
		{
			taken = RenderTarget.GetTemporary( 8, 8, ImageFormat.RGBA8888, ImageFormat.None, targetName: "recorded" );
			taken.Dispose();
		} );

		Assert.AreEqual( 1, recording.Returned, "kept for the replay" );
		using ( var meanwhile = RenderTarget.GetTemporary( 8, 8, ImageFormat.RGBA8888, ImageFormat.None, targetName: "recorded" ) )
			Assert.AreNotSame( taken, meanwhile, "not lent to anyone else before the replay" );

		recording.Clear();
		using var after = RenderTarget.GetTemporary( 8, 8, ImageFormat.RGBA8888, ImageFormat.None, targetName: "recorded" );
		Assert.AreSame( taken, after, "back in the pool once the recording is let go" );
	}

	/// <summary>
	/// A game's custom object drawn on the render thread with nothing recorded for it draws nothing and runs no game code
	/// (a miss, recorded by the next extract); on the main thread it runs its drawing as before. The engine's own custom
	/// objects aren't the game's.
	/// </summary>
	[TestMethod]
	public void GameCodeNeverRunsOnTheRenderThread()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new DrawnByTheGame( world );
			Assert.IsTrue( custom.IsGameDrawn, "a game's own type" );
			Assert.IsFalse( new SceneCustomObject( world ).IsGameDrawn, "the engine's, without an override" );
			Assert.IsTrue( new SceneCustomObject( world ) { RenderOverride = _ => { } }.IsGameDrawn, "an override is game code" );

			var misses = GameDrawExtract.Misses;
			RenderSync.MarkRenderThread( true );
			try
			{
				custom.RenderInternal();
			}
			finally
			{
				RenderSync.MarkRenderThread( false );
			}

			Assert.AreEqual( 0, custom.Calls, "no game code on the render thread" );
			Assert.AreEqual( misses + 1, GameDrawExtract.Misses, "counted as a miss" );

			custom.RenderInternal();
			Assert.AreEqual( 1, custom.Calls, "the main thread runs it" );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// The extract runs a game custom object's drawing for each camera in that camera's own scene's scope, as a camera drawn
	/// on the main thread does: <see cref="Time"/> in the drawing is its scene's clock, not the engine's real time the frame
	/// started with (standalone, the scene's tick has restored that by the time the game window extracts), nor another drawn
	/// camera's scene's. The real clock is back afterwards.
	/// </summary>
	[TestMethod]
	public void ExtractedDrawingsSeeTheirScenesTime()
	{
		ThreadSafe.MarkMainThread();
		var first = new Scene();
		var second = new Scene();
		var drawn = new List<CameraComponent>();
		var seen = new (bool Drew, float Now, double NowDouble, float Delta)[2];
		try
		{
			var scenes = new[] { first, second };
			for ( int i = 0; i < scenes.Length; i++ )
			{
				var scene = scenes[i];
				var index = i;
				var cameras = new List<CameraComponent>();
				using ( scene.Push() )
				{
					scene.CreateObject().Components.Create<CameraComponent>();
					var custom = new SceneCustomObject( scene.SceneWorld );
					custom.Flags.IsTranslucent = true;
					custom.RenderOverride = _ => seen[index] = (true, Time.Now, Time.NowDouble, Time.Delta);
					scene.ExtractRender( cameras );
				}

				Assert.AreEqual( 1, cameras.Count, "each scene's camera draws" );
				drawn.AddRange( cameras );
			}

			// Distinct clocks, whose doubles don't survive a float
			first.UpdateTimeFromHost( 1234.123456789 );
			first.UpdateTime( 0.05 );
			second.UpdateTimeFromHost( 77.000000123 );
			second.UpdateTime( 0.02 );
			Assert.AreNotEqual( first.TimeNow, (double)(float)first.TimeNow, "the first clock loses precision as a float" );
			Assert.AreNotEqual( second.TimeNow, (double)(float)second.TimeNow, "the second clock loses precision as a float" );

			// The engine's real time, as EngineLoop sets it for the frame
			const double realNow = 9000.123456789;
			using ( Time.Scope( realNow, 0.75 ) )
			{
				// New, then learned, then recorded
				for ( int i = 0; i < 3 && !(seen[0].Drew && seen[1].Drew); i++ ) GameDrawExtract.Extract( drawn, record: true );

				Assert.AreEqual( realNow, Time.NowDouble, "the real Time.NowDouble is back after the extract" );
				Assert.AreEqual( (float)realNow, Time.Now, "the real Time.Now is back after the extract" );
				Assert.AreEqual( 0.75f, Time.Delta, "the real Time.Delta is back after the extract" );
			}

			for ( int i = 0; i < scenes.Length; i++ )
			{
				var scene = scenes[i];
				Assert.IsTrue( seen[i].Drew, $"scene {i}'s drawing was recorded" );
				Assert.AreEqual( scene.TimeNow, seen[i].NowDouble, $"scene {i}'s drawing saw its scene's Time.NowDouble" );
				Assert.AreEqual( (float)scene.TimeNow, seen[i].Now, $"scene {i}'s drawing saw its scene's Time.Now" );
				Assert.AreEqual( (float)scene.TimeDelta, seen[i].Delta, $"scene {i}'s drawing saw its scene's Time.Delta" );
			}
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			first.Destroy();
			second.Destroy();
		}
	}

	/// <summary>
	/// Once warm, the extract records a game's custom objects every frame without allocating: its recordings, their copies of
	/// the vertices and attribute sets, and the scope the drawing runs in are all reused. (The game's own drawing here
	/// allocates nothing either.) In the allocation tests' category: run it with <c>DOTNET_TieredCompilation=0</c>.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void TheExtractAllocatesNothingOnceWarm()
	{
		ThreadSafe.MarkMainThread();
		var material = Material.Load( "materials/dev/primary_white.vmat" );
		var world = new SceneWorld();
		try
		{
			var vertices = new Vertex[3];
			var customs = new List<DrawnByTheGame>();
			for ( int i = 0; i < 4; i++ )
			{
				var custom = new DrawnByTheGame( world );
				custom.Flags.IsOpaque = true;
				custom.Flags.IsTranslucent = false;
				custom.Flags.CastShadows = true;
				var tint = i * 0.25f;
				custom.Draw = () =>
				{
					Graphics.SetupLighting( custom );
					Graphics.Attributes.Set( "Tint", tint );
					Graphics.Draw( vertices.AsSpan(), 3, material );
				};
				customs.Add( custom );
			}

			using var camera = new SceneCamera( "extract allocations" ) { World = world, Position = new Vector3( -100, 0, 0 ) };
			var cameras = new List<SceneCamera> { camera };

			// New, then learned (no frame drew them here: their slots come from their flags), then warm
			for ( int i = 0; i < 20; i++ ) GameDrawExtract.Extract( cameras, record: true );
			Assert.IsNull( GameDrawExtract.NotCovered, "recorded" );
			var recorded = GameDrawExtract.Recorded;

			var extracts = 0;
			Allocations.AssertSettles( "A warm extract", () =>
			{
				for ( int i = 0; i < 10; i++, extracts++ ) GameDrawExtract.Extract( cameras, record: true );
			} );

			Assert.AreEqual( recorded + extracts * customs.Count * 2, GameDrawExtract.Recorded, "each object recorded opaque and for shadows every extract" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>
	/// The view the extract records drawings with is kept from one extract to the next, but nothing of the slot it last
	/// recorded for: a slot's facts name the render world it was lit by, and holding that after a game closes kept the
	/// game's render world, and through its objects its scene, alive.
	/// </summary>
	[TestMethod]
	public void TheExtractKeepsNoRenderWorldBetweenDrawings()
	{
		ThreadSafe.MarkMainThread();
		var material = Material.Load( "materials/dev/primary_white.vmat" );
		var world = new SceneWorld();
		try
		{
			var vertices = new Vertex[3];
			var custom = new DrawnByTheGame( world );
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;
			custom.Draw = () => Graphics.Draw( vertices.AsSpan(), 3, material );

			using var camera = new SceneCamera( "extract world" ) { World = world, Position = new Vector3( -100, 0, 0 ) };
			var cameras = new List<SceneCamera> { camera };
			for ( int i = 0; i < 3; i++ ) GameDrawExtract.Extract( cameras, record: true );
			Assert.IsTrue( custom.DrawSlots?.List.Count > 0, "slots learned" );

			// As a frame that drew it leaves each slot: what its view was, the lighting world among it
			var lighting = new Borealis.RenderWorld();
			foreach ( var slot in custom.DrawSlots.List )
			{
				slot.Facts = new GameDrawExtract.ViewFacts
				{
					Known = true,
					Viewport = new RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ),
					CubeFace = -1,
					ColorFormat = ImageFormat.RGBA16161616F,
					LightingWorld = lighting
				};
			}

			var recorded = GameDrawExtract.Recorded;
			GameDrawExtract.Extract( cameras, record: true );
			Assert.IsTrue( GameDrawExtract.Recorded > recorded, "recorded with the slots' facts" );
			Assert.IsNull( GameDrawExtract.ViewFactsBetweenDrawings.LightingWorld, "the view lets go of the slot's render world" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>
	/// A renderer drawn from a camera's command list (<see cref="CommandList.DrawRenderer"/>) is the engine drawing the
	/// renderer's scene object again, which the render thread does too (it no longer keeps a frame on the main thread): drawn
	/// there, from its render object's transform, the picture is the one the main thread draws, and the list did draw.
	/// </summary>
	[TestMethod]
	public void RenderersDrawnFromCommandListsDrawTheSameOnTheRenderThread()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var light = scene.CreateObject();
			light.WorldRotation = Rotation.From( 45, 30, 0 );
			light.Components.Create<DirectionalLight>();

			var drawn = scene.CreateObject();
			drawn.WorldPosition = new Vector3( 0, 0, 0 );
			var renderer = drawn.Components.Create<ModelRenderer>();
			renderer.Model = Model.Load( "models/dev/box.vmdl" );

			var eye = scene.CreateObject();
			eye.WorldPosition = new Vector3( -200, 0, 20 );
			var camera = eye.Components.Create<CameraComponent>();
			camera.BackgroundColor = Color.Black;

			using var bitmap = new Bitmap( 64, 64 );
			Color32[] Frame( bool onRenderThread )
			{
				for ( int i = 0; i < 10; i++ )
				{
					System.Threading.Thread.Sleep( 20 );
					RenderSync.MarkRenderThread( onRenderThread );
					try
					{
						camera.RenderToBitmap( bitmap, false );
					}
					finally
					{
						RenderSync.MarkRenderThread( false );
					}
				}

				return bitmap.GetPixels32();
			}

			var without = Frame( false );

			// Drawn again in red after the opaque layer, at its own transform
			var list = new CommandList( "draw renderer" );
			list.DrawRenderer( renderer, new RendererSetup { Color = Color.Red } );
			camera.AddCommandList( list, Stage.AfterOpaque );

			var onMain = Frame( false );
			var onRenderThread = Frame( true );
			Assert.IsNull( RenderSync.GameDrawsInFrame, "no reason to draw on the main thread" );

			var changed = 0;
			var differing = 0;
			for ( int i = 0; i < onMain.Length; i++ )
			{
				if ( !onMain[i].Equals( without[i] ) ) changed++;
				if ( !onMain[i].Equals( onRenderThread[i] ) ) differing++;
			}

			Assert.IsTrue( changed > 20, $"the list drew ({changed} pixels changed)" );
			Assert.AreEqual( 0, differing, "the same picture drawn on the render thread" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A synchronous readback in a recorded drawing reads on the main thread and is counted as the drawing's sync point.
	/// </summary>
	[TestMethod]
	public void ReadbacksInARecordedDrawingAreSyncPoints()
	{
		ThreadSafe.MarkMainThread();
		var before = GameDrawExtract.SyncPoints;
		Record( new DrawRecording(), () =>
		{
			using var readback = RenderSync.Readback( "a test's readback" );
		} );

		Assert.AreEqual( before + 1, GameDrawExtract.SyncPoints );
	}

	/// <summary>
	/// A scene with a model and a game custom object drawing a model of its own, lit from its world, through
	/// <see cref="Graphics"/>: drawn as before (the drawing run in the frame), then with the extract recording it and the frame
	/// replaying it as the render thread does. The pictures are the same, the replayed frames run no game code, and each
	/// replays what its extract recorded.
	/// </summary>
	[TestMethod]
	public void ReplayedCustomObjectsDrawAsTheirDrawingDoes()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		const int size = 64;
		var model = Model.Load( "models/dev/box.vmdl" );
		var offset = model.Bounds.Size.y;
		var world = new SceneWorld();
		try
		{
			_ = new SceneDirectionalLight( world, Rotation.From( 45, 30, 0 ), Color.White );
			_ = new SceneModel( world, model, new Transform( new Vector3( 0, offset, 0 ) ) );
			var at = new Transform( new Vector3( 0, -offset, 0 ), Rotation.From( 0, 30, 0 ) );
			var tint = RenderAttributes.CreateManaged();
			var custom = new DrawnByTheGame( world ) { Transform = at, Bounds = model.Bounds.Transform( at ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;
			custom.Draw = () =>
			{
				Graphics.SetupLighting( custom );
				tint.Set( "g_vColorTint", new Color( 1, 0.5f, 0.25f ) );
				Graphics.DrawModel( model, at, tint );
			};

			using var camera = new SceneCamera( "extract" ) { World = world, Position = new Vector3( -offset * 4, 0, offset ), Rotation = Rotation.From( 10, 0, 0 ), FieldOfView = 60, BackgroundColor = Color.Black };
			using var bitmap = new Bitmap( size, size );
			var cameras = new List<SceneCamera> { camera };

			// As before: the drawing runs in the frame
			for ( int i = 0; i < 10; i++ )
			{
				System.Threading.Thread.Sleep( 20 );
				camera.RenderToBitmap( bitmap );
			}

			var direct = bitmap.GetPixels32();
			Assert.IsTrue( custom.Calls > 0, "drawn" );

			// The extract first sees it new: that frame draws on the main thread and learns what it draws in
			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( "a new custom object", GameDrawExtract.NotCovered );
			GameDrawExtract.Learning( true );
			try
			{
				camera.RenderToBitmap( bitmap );
			}
			finally
			{
				GameDrawExtract.Learning( false );
			}

			var replays = GameDrawExtract.Replays;
			var misses = GameDrawExtract.Misses;
			for ( int i = 0; i < 5; i++ )
			{
				GameDrawExtract.Extract( cameras, record: true );
				Assert.IsNull( GameDrawExtract.NotCovered, "recorded: the frame needs no main thread" );

				var calls = custom.Calls;
				RenderSync.MarkRenderThread( true );
				try
				{
					camera.RenderToBitmap( bitmap );
				}
				finally
				{
					RenderSync.MarkRenderThread( false );
				}

				Assert.AreEqual( calls, custom.Calls, "no game code in a replayed frame" );
			}

			var replayed = bitmap.GetPixels32();
			Assert.IsTrue( GameDrawExtract.Replays > replays, "replayed" );
			Assert.AreEqual( misses, GameDrawExtract.Misses, "nothing asked for that wasn't recorded" );

			var differing = 0;
			for ( int i = 0; i < direct.Length; i++ )
			{
				if ( !direct[i].Equals( replayed[i] ) ) differing++;
			}

			Assert.AreEqual( 0, differing, "the same picture replayed as drawn" );

			// Not lost: the right half (the custom object) has its tinted model in it
			var right = 0;
			for ( int y = 0; y < size; y++ )
			{
				for ( int x = size / 2; x < size; x++ )
				{
					if ( replayed[y * size + x].r > 8 ) right++;
				}
			}

			Assert.IsTrue( right > 20, $"the custom object drew ({right} pixels)" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}
}
