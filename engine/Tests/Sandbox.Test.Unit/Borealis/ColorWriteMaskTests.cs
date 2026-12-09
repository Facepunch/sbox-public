using Borealis.Source2.Shaders;
using Borealis.Vulkan;

namespace BorealisTests;

/// <summary>
/// A Source 2 colour write mask of 0 writes no channel. Borealis's own 0 means every channel.
/// </summary>
[TestClass]
public class ColorWriteMaskTests
{
	[TestMethod]
	public void ColorWriteDisabledWritesNoChannels()
	{
		Assert.IsTrue( RenderStateNames.TryParse( "ColorWriteEnable0", "false", out var id, out var variable ) );

		var state = ShaderPipelineState.Resolve( null, [(id, variable)], null );

		Assert.AreEqual( BlendState.NoChannels, state.Blend[0].WriteMask );
	}
}
