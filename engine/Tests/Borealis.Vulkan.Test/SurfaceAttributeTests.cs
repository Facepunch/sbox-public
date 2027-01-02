using Borealis.Backend;

namespace BorealisVulkanTests;

/// <summary>
/// The scene attributes of materials whose <c>.shader</c> is gone (a surface alone): what the scene reads for an object's
/// layers (<c>overlay</c>, <c>bWantsFBCopyTexture</c>, <c>NoZPrepass</c>) comes from the surface's module for the
/// material's features, as it came from the <c>.shader</c>'s static combos.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceAttributeTests : GpuTest
{
	sealed class TestSurface() : SurfaceMaterial( "test", 16, 0 );

	[TestMethod]
	public void VertexAnimationFollowsReplacedFileAttributes()
	{
		using var surface = new TestSurface();
		Assert.IsFalse( surface.AnimatesVertices.Value );
		foreach ( var value in new[] { 1, 0, 1 } )
		{
			surface.SetAttributes( "test", null, new Borealis.Source2.Materials.MaterialFile
			{
				IntAttributes = new Dictionary<string, int> { ["AnimatesVertices"] = value }
			} );
			Assert.AreEqual( value != 0, surface.AnimatesVertices );
			Assert.AreEqual( value != 0, surface.AnimatesVertices );
		}
	}

	/// <summary>
	/// A static_overlay material is an overlay, so a map's decals draw in the static overlay layer and not the translucent
	/// one; default (refractive) glass wants the frame buffer copy; standard's materials are neither.
	/// </summary>
	[TestMethod]
	public void SurfacesAloneAnswerTheirModulesAttributes()
	{
		using var backend = new BackendDevice( Device );
		if ( backend.CreateRawMaterial( "raw overlay", "shaders/static_overlay.shader" ) is not ConvertedMaterial overlay ) { Assert.Inconclusive( "static_overlay isn't drawn as a surface here" ); return; }
		if ( backend.CreateRawMaterial( "raw glass", "shaders/glass.shader" ) is not ConvertedMaterial glass ) { Assert.Inconclusive( "glass isn't drawn as a surface here" ); return; }
		if ( backend.CreateRawMaterial( "raw complex", "shaders/complex.shader" ) is not ConvertedMaterial standard ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }

		Assert.IsTrue( overlay.Attribute( "overlay", false ), "static_overlay declares overlay" );
		Assert.IsFalse( overlay.Attribute( "NoZPrepass", false ), "an opaque overlay (blend mode 0) isn't NoZPrepass" );
		Assert.IsTrue( glass.Attribute( "bWantsFBCopyTexture", false ), "refractive glass (quality 0) reads the frame buffer copy" );
		Assert.IsFalse( glass.Attribute( "overlay", false ) );
		Assert.IsFalse( standard.Attribute( "overlay", false ) );
		Assert.IsFalse( standard.Attribute( "bWantsFBCopyTexture", false ) );
		Assert.IsTrue( standard.Attribute( "overlay", true ), "an attribute the module doesn't declare is the fallback" );
	}

	/// <summary>
	/// A compiled material naming a shader alias (complex, simple; <c>.shader</c> or <c>.vfx</c>) or a surface that only infers
	/// the attribute (blendable, glass) that doesn't set
	/// <c>NeedsLightProbe</c> itself needs a probe the engine's flags miss (<see cref="Borealis.GpuMaterial.NeedsUnflaggedLightProbe"/>),
	/// as its surface and as its <c>.shader</c> material: the engine reads the attribute from the alias's old compiled shader,
	/// which lacks it. Not one that sets the attribute (either way), one that reads no baked light from a probe
	/// (<c>UsesBakedLightingFromProbe</c> 0), nor one naming the shader the alias stands for.
	/// </summary>
	[TestMethod]
	public void LegacyMaterialsNeedAProbeTheEngineDoesntFlag()
	{
		using var backend = new BackendDevice( Device );
		static Borealis.Source2.Materials.MaterialFile File( string shader, int? needsProbe = null, int? usesProbe = null ) => new()
		{
			Name = "materials/legacy_prop.vmat",
			Shader = shader,
			Ints = new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = new Dictionary<string, float[]>(),
			Textures = new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>( new[] { ("NeedsLightProbe", needsProbe), ("UsesBakedLightingFromProbe", usesProbe) }
				.Where( a => a.Item2 is not null ).Select( a => KeyValuePair.Create( a.Item1, a.Item2.Value ) ) ),
		};

		bool Loaded( Borealis.Source2.Materials.MaterialFile file, bool? probe = true )
		{
			using var material = backend.LoadMaterial( "prop", file );
			if ( probe is { } needs ) Assert.AreEqual( needs, material.NeedsLightProbe, $"{file.Shader}: drawn as a shader that needs a probe ({material.GetType().Name})" );
			return material.NeedsUnflaggedLightProbe;
		}

		bool Classic( string shader, Borealis.Source2.Materials.MaterialFile file )
		{
			using var material = new BackendMaterial( "prop", backend.Shaders.Load( shader ), file, null );
			return material.NeedsUnflaggedLightProbe;
		}

		foreach ( var legacy in new[] { "shaders/complex.shader", "shaders/simple.shader", "complex.vfx" } )
		{
			Assert.IsTrue( Loaded( File( legacy ) ), $"{legacy}: the engine's flags miss it" );
			Assert.IsTrue( Classic( legacy, File( legacy ) ), $"{legacy}: as its .shader material" );
			Assert.IsFalse( Loaded( File( legacy, 1 ) ), $"{legacy}: one setting the attribute is flagged by the engine" );
			Assert.IsFalse( Classic( legacy, File( legacy, 0 ) ), $"{legacy}: one turning it off isn't lit from a probe" );
			Assert.IsFalse( Loaded( File( legacy, usesProbe: 0 ), probe: null ), $"{legacy}: one reading no baked light from a probe, as its surface" );
			Assert.IsFalse( Classic( legacy, File( legacy, usesProbe: 0 ) ), $"{legacy}: and as its .shader material" );
		}

		// A surface that only infers the attribute (blendable, glass) leaves it out of its compiled shader too
		foreach ( var surface in new[] { "shaders/blendable.shader", "shaders/glass.shader" } )
		{
			Assert.IsTrue( Loaded( File( surface ) ), $"{surface}: the engine's flags miss it" );
			Assert.IsFalse( Loaded( File( surface, 1 ) ), $"{surface}: one setting the attribute is flagged by the engine" );
			Assert.IsFalse( Loaded( File( surface, usesProbe: 0 ), probe: null ), $"{surface}: one reading no baked light from a probe" );
		}

		Assert.IsFalse( Classic( "shaders/standard.shader", File( "shaders/standard.shader" ) ), "standard's compiled shader declares the attribute itself" );
		Assert.IsFalse( Classic( "shaders/complex.shader", null ), "a material with no compiled file" );
	}
}
