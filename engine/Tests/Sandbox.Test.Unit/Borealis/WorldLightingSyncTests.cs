using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// A world's lighting with a render thread (docs/reference/borealis-render-thread.md): the sync point copies it with the
/// world's objects, so the frame handed over draws with the lighting the game left there however the game changes the
/// scene meanwhile. A world the sync point doesn't write (a tool's, written by its views) is lit where it's drawn, and
/// serially every view's prepare writes it as before.
/// </summary>
[TestClass, DoNotParallelize]
public class WorldLightingSyncTests
{
	[UnmanagedCallersOnly]
	static void NoWind( IntPtr strength, IntPtr direction ) { }

	/// <summary>Lighting reads the world's wind from native's settings: none here.</summary>
	internal static unsafe void WithoutNativeWind()
	{
		if ( NativeEngine.RenderTools.__N.RenderTools_GetWorldWind == null ) NativeEngine.RenderTools.__N.RenderTools_GetWorldWind = &NoWind;
	}

	/// <summary>Run <paramref name="action"/> on a thread marked as the render thread, as the frame handed over draws.</summary>
	internal static void OnRenderThread( Action action )
	{
		Exception error = null;
		var thread = new Thread( () =>
		{
			ThreadSafe.MarkRenderThread();
			try { action(); }
			catch ( Exception e ) { error = e; }
		} );
		thread.Start();
		thread.Join();
		if ( error is not null ) throw new AggregateException( error );
	}

	bool deferred, overlapping;

	[TestInitialize]
	public void Begin()
	{
		ThreadSafe.MarkMainThread();
		WithoutNativeWind();
		deferred = RenderSync.DeferWrites;
		overlapping = RenderSync.Overlapping;
	}

	[TestCleanup]
	public void End()
	{
		RenderSync.DeferWrites = deferred;
		RenderSync.Overlapping = overlapping;
	}

	/// <summary>
	/// From the first frame: the sync point writes the lighting, and a change the game makes right after it is the next
	/// frame's, not the one drawing on the render thread.
	/// </summary>
	[TestMethod]
	public void TheFrameHandedOverKeepsItsSyncPointsLighting()
	{
		RenderSync.DeferWrites = true;
		RenderSync.Overlapping = true;
		var world = new SceneWorld { AmbientLightColor = Color.Red };
		var render = new WorldRender( world );
		try
		{
			// Something made, so the first frame's sync point prepares the world
			_ = new SceneDynamicObject( world );
			Assert.IsFalse( render.HasPrepared, "the world's first frame" );

			RenderSync.Run();
			Assert.IsTrue( render.HasPrepared );
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "written at the first frame's sync point" );

			world.AmbientLightColor = Color.Blue;
			OnRenderThread( render.Prepare );
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "the frame handed over keeps its sync point's lighting" );

			RenderSync.Run();
			Assert.AreEqual( Color.Blue, render.World.Lighting.AmbientColor, "the next sync point copies the change" );
			world.AmbientLightColor = Color.Green;
			OnRenderThread( render.Prepare );
			Assert.AreEqual( Color.Blue, render.World.Lighting.AmbientColor, "and that frame keeps it" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}

	/// <summary>
	/// A world with nothing made in it yet is lit at the sync point too: its first frame on the render thread doesn't read the
	/// game's fog volumes while the game adds one.
	/// </summary>
	[TestMethod]
	public void AnEmptyWorldsFirstFrameKeepsItsSyncPointsLighting()
	{
		RenderSync.DeferWrites = true;
		RenderSync.Overlapping = true;
		var world = new SceneWorld { AmbientLightColor = Color.Red };
		var render = new WorldRender( world );
		try
		{
			Assert.AreEqual( 0, render.PendingChanges, "nothing made" );
			RenderSync.Run();
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "lit at the sync point" );

			world.AmbientLightColor = Color.Blue;
			_ = new SceneFogVolume( world, Transform.Zero, BBox.FromPositionAndSize( 0, 20 ) );
			OnRenderThread( render.Prepare );
			Assert.AreEqual( 0, render.World.FogVolumes.Count, "the fog volume added after the hand-over is the next frame's" );
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "and so is the ambient change" );

			RenderSync.Run();
			Assert.AreEqual( 1, render.World.FogVolumes.Count, "the next sync point copies the fog volume" );
			Assert.AreEqual( Color.Blue, render.World.Lighting.AmbientColor );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}

	/// <summary>
	/// A 3D skybox attached to a world already drawn gets its renderer at the sync point, lit there: its first frame on the
	/// render thread (whose skybox prepare would otherwise make it there) doesn't read the skybox world's fog volumes and
	/// ambient light as the game changes them right after the hand-over.
	/// </summary>
	[TestMethod]
	public void ANewlyAttachedSkyboxIsLitAtTheSyncPoint()
	{
		RenderSync.DeferWrites = true;
		RenderSync.Overlapping = true;
		var world = new SceneWorld();
		var sky = new SceneWorld { AmbientLightColor = Color.Red };
		var made = new List<WorldRender>();
		WorldRender RenderFor( SceneWorld of )
		{
			if ( of.Render is WorldRender known ) return known;
			var fresh = new WorldRender( of, RenderFor );
			made.Add( fresh );
			return fresh;
		}

		_ = RenderFor( world );
		try
		{
			RenderSync.Run();
			Assert.IsNull( sky.Render, "no skybox yet" );

			_ = new SceneSkybox3D( world, sky );
			RenderSync.Run();
			var skyRender = sky.Render as WorldRender;
			Assert.IsNotNull( skyRender, "the skybox world's renderer is made at the sync point" );
			Assert.AreEqual( Color.Red, skyRender.World.Lighting.AmbientColor, "and lit there" );

			sky.AmbientLightColor = Color.Blue;
			_ = new SceneFogVolume( sky, Transform.Zero, BBox.FromPositionAndSize( 0, 20 ) );
			OnRenderThread( () => RenderFor( sky ).Prepare() );
			Assert.AreSame( skyRender, RenderFor( sky ), "the views find it" );
			Assert.AreEqual( Color.Red, skyRender.World.Lighting.AmbientColor, "the frame handed over keeps the sync point's" );
			Assert.AreEqual( 0, skyRender.World.FogVolumes.Count, "the fog volume added after is the next frame's" );

			RenderSync.Run();
			Assert.AreEqual( Color.Blue, skyRender.World.Lighting.AmbientColor );
			Assert.AreEqual( 1, skyRender.World.FogVolumes.Count );
		}
		finally
		{
			foreach ( var each in made ) each.Dispose();
			sky.Delete();
			world.Delete();
		}
	}

	/// <summary>
	/// A tool's world (<see cref="SceneWorld.WrittenByItsViews"/>) isn't written at the sync point, its lighting neither: the
	/// view drawing it lights it, on whichever thread it draws.
	/// </summary>
	[TestMethod]
	public void AViewOwnedWorldIsLitWhereItsDrawn()
	{
		var world = new SceneWorld { WrittenByItsViews = true, AmbientLightColor = Color.Red };
		var render = new WorldRender( world );
		try
		{
			render.Prepare();
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "its view lit it" );

			RenderSync.DeferWrites = true;
			RenderSync.Overlapping = true;
			world.AmbientLightColor = Color.Blue;
			RenderSync.Run();
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "not at the sync point" );

			render.Prepare();
			Assert.AreEqual( Color.Blue, render.World.Lighting.AmbientColor, "its view on the main thread lights it" );

			world.AmbientLightColor = Color.Green;
			RenderSync.Run();
			OnRenderThread( render.Prepare );
			Assert.AreEqual( Color.Green, render.World.Lighting.AmbientColor, "one the sync point didn't light is lit where it's drawn" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}

	/// <summary>
	/// Serially (no frame drawing on another thread) the sync point leaves lighting to the views, and a prepare outside any
	/// sync point (a view drawn before it, a tool's render) writes what changed.
	/// </summary>
	[TestMethod]
	public void SeriallyEveryPrepareLights()
	{
		RenderSync.DeferWrites = true;
		RenderSync.Overlapping = false;
		var world = new SceneWorld { AmbientLightColor = Color.Red };
		var render = new WorldRender( world );
		try
		{
			_ = new SceneDynamicObject( world );
			render.Prepare();
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "the first view lit it" );

			world.AmbientLightColor = Color.Blue;
			_ = new SceneDynamicObject( world );
			RenderSync.Run();
			Assert.AreEqual( Color.Red, render.World.Lighting.AmbientColor, "the serial sync point leaves lighting to the views" );

			render.Prepare();
			Assert.AreEqual( Color.Blue, render.World.Lighting.AmbientColor, "the view lights it" );

			world.AmbientLightColor = Color.Green;
			render.Prepare();
			Assert.AreEqual( Color.Green, render.World.Lighting.AmbientColor, "a prepare outside a sync point lights it too" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}
}
