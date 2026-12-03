using System;

namespace SceneTests;

/// <summary>
/// Lighting the managed renderer's render takes from a world and its extra worlds, as native's light binner takes it.
/// </summary>
[TestClass]
public class WorldLightingTests
{
	static readonly Type RenderType = Type.GetType( "Sandbox.Rendering.Bridge.WorldRender, Sandbox.Rendering", true );

	static (IDisposable Render, Borealis.RenderWorld World) Render( SceneWorld world ) => Render( [world] );

	static (IDisposable Render, Borealis.RenderWorld World) Render( object[] arguments )
	{
		var render = (IDisposable)Activator.CreateInstance( RenderType, arguments );
		return (render, (Borealis.RenderWorld)RenderType.GetProperty( "World" ).GetValue( render ));
	}

	static void Prepare( IDisposable render ) => RenderType.GetMethod( "Prepare" ).Invoke( render, null );

	/// <summary>
	/// A world with several directional lights has one sun, the last enabled one added, as native's binner keeps the last
	/// directional light in its list (the others light as extra suns, <see cref="OtherDirectionalLightsAreExtraSuns"/>).
	/// </summary>
	[TestMethod]
	public void TheLastEnabledDirectionalLightIsTheSun()
	{
		var world = new SceneWorld();
		try
		{
			var first = new SceneDirectionalLight( world, Rotation.From( 45, 0, 0 ), Color.Red );
			var last = new SceneDirectionalLight( world, Rotation.From( 60, 90, 0 ), Color.Blue );
			var (render, renderWorld) = Render( world );
			using var disposeRender = render;

			Prepare( render );
			Assert.AreEqual( Color.Blue, renderWorld.Lighting.SunColor );

			last.RenderingEnabled = false;
			Prepare( render );
			Assert.AreEqual( Color.Red, renderWorld.Lighting.SunColor );

			last.RenderingEnabled = true;
			first.Delete();
			Prepare( render );
			Assert.AreEqual( Color.Blue, renderWorld.Lighting.SunColor );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// Native lights with the sun alone; here every other enabled directional light lights too, as an extra sun, in the order
	/// they were added.
	/// </summary>
	[TestMethod]
	public void OtherDirectionalLightsAreExtraSuns()
	{
		var world = new SceneWorld();
		try
		{
			var first = new SceneDirectionalLight( world, Rotation.From( 45, 0, 0 ), Color.Red );
			var second = new SceneDirectionalLight( world, Rotation.From( 30, 45, 0 ), Color.Green ) { ShadowsEnabled = false };
			var last = new SceneDirectionalLight( world, Rotation.From( 60, 90, 0 ), Color.Blue );
			var (render, renderWorld) = Render( world );
			using var disposeRender = render;
			var lighting = renderWorld.Lighting;

			Prepare( render );
			Assert.AreEqual( Color.Blue, lighting.SunColor );
			Assert.AreEqual( 2, lighting.ExtraSuns.Count );
			Assert.AreEqual( Color.Red, lighting.ExtraSuns[0].Color );
			Assert.AreEqual( Color.Green, lighting.ExtraSuns[1].Color );
			Assert.IsTrue( lighting.ExtraSuns[0].Direction.Distance( -first.WorldDirection ) < 1e-5f, "the way its light travels, as the sun's" );
			Assert.IsTrue( lighting.ExtraSuns[0].Shadows );
			Assert.IsFalse( lighting.ExtraSuns[1].Shadows );

			second.RenderingEnabled = false;
			Prepare( render );
			Assert.AreEqual( 1, lighting.ExtraSuns.Count );
			Assert.AreEqual( Color.Red, lighting.ExtraSuns[0].Color );

			// The last one turned off: the one before it is the sun, and no other is left
			last.RenderingEnabled = false;
			Prepare( render );
			Assert.AreEqual( Color.Red, lighting.SunColor );
			Assert.AreEqual( 0, lighting.ExtraSuns.Count );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// Each directional light says what it is, for the inspector: the primary sun, and why, an extra sun, and what that leaves
	/// out, or neither. An extra sun's shadow bias reaches its shadow as the sun's does.
	/// </summary>
	[TestMethod]
	public void EachDirectionalLightSaysWhatItIs()
	{
		var world = new SceneWorld();
		try
		{
			var first = new SceneDirectionalLight( world, Rotation.From( 45, 0, 0 ), Color.Red ) { ShadowBias = 0.25f };
			var off = new SceneDirectionalLight( world, Rotation.From( 30, 45, 0 ), Color.Green ) { RenderingEnabled = false };
			var last = new SceneDirectionalLight( world, Rotation.From( 60, 90, 0 ), Color.Blue );
			var (render, renderWorld) = Render( world );
			using var disposeRender = render;

			Prepare( render );
			StringAssert.StartsWith( last.ShadowStatus, "Primary sun, as the last enabled directional light added" );
			StringAssert.StartsWith( first.ShadowStatus, "Extra sun: a directional light added after it is the primary sun" );
			StringAssert.StartsWith( off.ShadowStatus, "Not lighting" );
			Assert.AreEqual( 0.25f, renderWorld.Lighting.ExtraSuns[0].ShadowBias );

			last.RenderingEnabled = false;
			Prepare( render );
			StringAssert.StartsWith( first.ShadowStatus, "Primary sun" );
			StringAssert.StartsWith( last.ShadowStatus, "Not lighting" );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A sun's shadow report belongs to the light whose role it was: a black directional light added after a shadowed sun
	/// takes the primary role without the old sun's cascades in its status, and an extra sun moving into another's place
	/// doesn't show that one's map.
	/// </summary>
	[TestMethod]
	public void ASunsReportDoesntPassToTheLightTakingItsRole()
	{
		var world = new SceneWorld();
		try
		{
			var a = new SceneDirectionalLight( world, Rotation.From( 45, 0, 0 ), Color.Red );
			var b = new SceneDirectionalLight( world, Rotation.From( 30, 45, 0 ), Color.Green );
			var (render, renderWorld) = Render( world );
			using var disposeRender = render;
			var lighting = renderWorld.Lighting;
			static void Drew( Borealis.Shadows.ShadowReportSlot slot, int resolution, int maps )
				=> Borealis.Shadows.ShadowReportSlot.Publish( [(slot, new Borealis.Shadows.ShadowReport { Frame = 1, Resolution = resolution, Maps = maps })] );

			// b is the sun, a the extra sun; a frame drew both
			Prepare( render );
			Drew( lighting.SunShadowReport, 2048, 3 );
			Drew( lighting.ExtraSunShadowReports[0], 2048, 1 );
			StringAssert.Contains( b.ShadowStatus, "3 cascades of 2048" );

			// A black one added last is the sun now: none of b's cascades, and it says it lights nothing once drawn
			var dark = new SceneDirectionalLight( world, Rotation.From( 60, 90, 0 ), Color.Black );
			Prepare( render );
			StringAssert.StartsWith( dark.ShadowStatus, "Primary sun" );
			Assert.IsFalse( dark.ShadowStatus.Contains( "cascades of" ), dark.ShadowStatus );
			Drew( lighting.SunShadowReport, 0, 0 );

			// a turned off: b takes extra sun slot 0, without a's map
			Drew( lighting.ExtraSunShadowReports[1], 1024, 1 );
			a.RenderingEnabled = false;
			Prepare( render );
			StringAssert.StartsWith( b.ShadowStatus, "Extra sun" );
			Assert.IsFalse( b.ShadowStatus.Contains( "2048" ), b.ShadowStatus );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A point light's shadow bias reaches the renderer's light through the scene light bridge.
	/// </summary>
	[TestMethod]
	public void LocalShadowBiasReachesTheRenderer()
	{
		var world = new SceneWorld();
		try
		{
			var light = new ScenePointLight( world, new Vector3( 10, 0, 0 ), 100, Color.White ) { ShadowBias = 0.02f };
			var (render, renderWorld) = Render( world );
			using var disposeRender = render;
			Prepare( render );
			Assert.IsNotNull( light.RenderLight, "drawn by the renderer" );
			Assert.AreEqual( 0.02f, light.RenderLight.ShadowBias );

			light.ShadowBias = 0.05f;
			Prepare( render );
			Assert.AreEqual( 0.05f, light.RenderLight.ShadowBias, "and a change to it" );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// An extra world's light probe volume is drawn in the main world that includes it, with the extra world's number, so it
	/// lights the views that draw that world (a native tool's preview map lights the model it shows).
	/// </summary>
	[TestMethod]
	public void ExtraWorldProbeVolumesLightViewsDrawingThem()
	{
		var world = new SceneWorld();
		var extra = new SceneWorld();
		try
		{
			using var texture = Texture.CreateVolume( 2, 2, 12 ).Finish();
			var probe = new SceneLightProbe( extra, texture, null, null, new BBox( new Vector3( -100 ), new Vector3( 100 ) ), Transform.Zero, 0, 0 );
			var (host, hostWorld) = Render( world );
			using var disposeHost = host;
			var (render, extraWorld) = Render( extra );
			using var disposeRender = render;
			hostWorld.Include( new Borealis.RenderWorld() );
			hostWorld.Include( new Borealis.RenderWorld() );
			Assert.AreEqual( 3, hostWorld.Include( extraWorld ) );

			Prepare( host );
			Prepare( render );
			hostWorld.RefreshDrawnVolumes();
			Assert.AreEqual( 0, hostWorld.LightProbeVolumes.Count, "the main world's own" );
			Assert.AreEqual( 1, hostWorld.DrawnLightProbeVolumes.Count );

			var volume = hostWorld.DrawnLightProbeVolumes[0];
			Assert.AreEqual( 3, volume.SubWorld );
			Assert.IsTrue( volume.ShownIn( 1UL << 2 ), "a view drawing the extra world" );
			Assert.IsFalse( volume.ShownIn( 0 ), "a view drawing only the main world" );
			Assert.AreEqual( 0, extraWorld.DrawnLightProbeVolumes[0].SubWorld, "the extra world drawn as itself" );

			probe.Delete();
			Prepare( render );
			hostWorld.RefreshDrawnVolumes();
			Assert.AreEqual( 0, hostWorld.DrawnLightProbeVolumes.Count );
		}
		finally
		{
			extra.Delete();
			world.Delete();
		}
	}
}
