using Borealis.Slang;

namespace BorealisVulkanTests;

/// <summary>
/// Whether a surface's materials can draw translucent (<see cref="SurfaceStateLayout.CanDrawTranslucent"/>), which decides
/// whether its translucent colour stages are compiled: a field rule that can only keep it opaque (<c>Blend: Opaque</c>,
/// <c>Translucent: false</c>) can't make it; one that can pick a blend or set translucent can.
/// </summary>
[TestClass]
public class SurfaceStateRuleTests
{
	static SurfaceStateLayout With( string rules ) => new( SurfaceRenderDefaults.None, SurfaceStateRule.Parse( rules ).Select( r => new SurfaceStateField( r, 0, false ) ).ToArray() );

	[TestMethod]
	public void MaterialCanOptIntoTheDeclaredDepthBias()
	{
		var defaults = SurfaceRenderDefaults.None with { DepthBias = 250, SlopeDepthBias = 0.5f };
		var layout = With( "DepthBias" ) with { Defaults = defaults };
		var enabled = layout.Resolve( [1, 0, 0, 0] );
		Assert.AreEqual( 250f, enabled.DepthBias );
		Assert.AreEqual( 0.5f, enabled.SlopeDepthBias );
		Assert.IsFalse( layout.Resolve( [0, 0, 0, 0] ).HasDepthBias );
		Assert.AreEqual( enabled, new SurfaceStateLayout( defaults, [] ).Resolve( [] ) );
	}

	[TestMethod]
	public void OnlyRulesThatCanMakeItTranslucentCount()
	{
		Assert.IsFalse( SurfaceStateLayout.Opaque.CanDrawTranslucent );
		foreach ( var rules in new[] { "Blend: Opaque", "Translucent: false", "Blend: Opaque; Translucent: false", "AlphaTest", "TwoSided" } )
			Assert.IsFalse( With( rules ).CanDrawTranslucent, rules );

		foreach ( var rules in new[] { "Blend", "Blend: Alpha", "Blend: Opaque, Additive", "Translucent", "Translucent: true", "Translucent: false, true", "Blend: Opaque; Translucent" } )
			Assert.IsTrue( With( rules ).CanDrawTranslucent, rules );

		Assert.IsTrue( new SurfaceStateLayout( SurfaceRenderDefaults.None with { Blend = SurfaceBlend.Alpha }, [] ).CanDrawTranslucent, "blended by default" );
		Assert.IsTrue( new SurfaceStateLayout( SurfaceRenderDefaults.None with { Translucent = true }, [] ).CanDrawTranslucent, "translucent by default" );
	}
}
