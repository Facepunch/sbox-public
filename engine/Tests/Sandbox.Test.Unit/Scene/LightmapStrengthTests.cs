namespace SceneTests;

/// <summary>
/// Covers how a bake stores its lights' strengths, without the GPU.
/// </summary>
[TestClass]
public class LightmapStrengthTests
{
	/// <summary>
	/// Each light's strengths are stored divided by the most one sample of it gives, whichever channel it's in, so a light with
	/// tiny strengths still fills 0 to 1. A light whose colour is 10000 is capped at 10 over it, and clips next to itself.
	/// </summary>
	[TestMethod]
	public void NormalizesEachLightsStrengths()
	{
		const uint empty = 0xFFFFFFFF;
		static uint Indices( uint c0, uint c1, uint c2 ) => 0xFF000000u | c0 | (c1 << 8) | (c2 << 16);
		var indices = new[] { Indices( 0, 1, 2 ), Indices( 1, 0, 2 ), empty };
		var strengths = new[] { new Vector4( 4e-4f, 2.0f, 2.64f, 0 ), new Vector4( 4.0f, 2e-4f, 2e-3f, 0 ), new Vector4( 9, 9, 9, 9 ) };

		var scales = BakedLightmap.NormalizeStrengths( strengths, indices, [1, 1, 10000], 4 );

		Assert.AreEqual( 1e-4f, scales[0], 1e-9f );
		Assert.AreEqual( 1.0f, scales[1], 1e-6f );
		Assert.AreEqual( 1e-3f, scales[2], 1e-9f );
		Assert.AreEqual( 4.0f, strengths[0].x, 1e-4f );
		Assert.AreEqual( 2.0f, strengths[1].y, 1e-4f );
		Assert.AreEqual( 4.0f, strengths[1].x, 1e-4f );
		Assert.AreEqual( 4.0f, strengths[0].z, 1e-4f );
		Assert.AreEqual( 2.0f, strengths[1].z, 1e-3f );
		Assert.AreEqual( new Vector4( 9, 9, 9, 9 ), strengths[2] );
	}
}
