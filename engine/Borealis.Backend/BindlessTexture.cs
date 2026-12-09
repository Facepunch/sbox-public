using Borealis.Gpu;
using Borealis.Vulkan;

namespace Borealis.Backend;

/// <summary>How a shader reaches a texture through the bindless table.</summary>
public enum BindlessAccess
{
	/// <summary>Sampled slot in <see cref="ImageLayout.ShaderRead"/>.</summary>
	Sampled,

	/// <summary>Storage slot in <see cref="ImageLayout.General"/>.</summary>
	Storage,
}

/// <summary>
/// A texture bound by index through <see cref="ShaderAttributes.SetBindless"/>. Sampling covers <paramref name="MipCount"/> mips starting at <paramref name="FirstMip"/> (zero count means all remaining mips).
/// Storage access covers one mip. The dispatch transitions the declared mips and supplies their view's slot to the matching shader constant.
/// </summary>
public readonly record struct BindlessTexture( TextureHandle Texture, BindlessAccess Access, int FirstMip = 0, int MipCount = 0 )
{
	/// <summary>Whether the texture's own slot is the one: the whole texture sampled, or mip 0 written.</summary>
	public bool OwnSlot => FirstMip == 0 && (Access == BindlessAccess.Storage || MipCount == 0);

	/// <summary>The declared mips as a mask (mip <c>i</c> is bit <c>i</c>) of a texture of <paramref name="mips"/> mips.</summary>
	public ulong Mask( int mips )
	{
		var count = Access == BindlessAccess.Storage ? 1 : MipCount == 0 ? mips - FirstMip : MipCount;
		if ( count <= 0 || FirstMip >= 64 ) return 0;
		return (count >= 64 ? ulong.MaxValue : (1UL << count) - 1) << FirstMip;
	}
}
