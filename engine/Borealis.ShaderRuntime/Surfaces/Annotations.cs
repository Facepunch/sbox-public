namespace Borealis.Slang;

/// <summary>What a global's vfx annotations say: the attribute it's bound from, its default, and sampler state.</summary>
public sealed class Annotations
{
	/// <summary>The render attribute it's bound from (<c>Attribute( "X" )</c>); null for none.</summary>
	public string Attribute { get; set; }

	/// <summary>Its default value (<c>Default</c> to <c>Default4</c>); null for none.</summary>
	public float[] Default { get; set; }

	/// <summary><c>SrgbRead( true )</c>.</summary>
	public bool SrgbRead { get; set; }

	/// <summary>Sampler state (<c>Filter</c>, <c>AddressU/V/W</c>, <c>MaxAniso</c>, <c>ComparisonFunc</c>), as written.</summary>
	public string Filter { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressU { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressV { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressW { get; set; }

	/// <inheritdoc cref="Filter"/>
	public int MaxAniso { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string Comparison { get; set; }

	/// <summary><c>SpecializedConstant()</c>: vfx makes it a specialization constant; here it stays a constant.</summary>
	public bool Specialized { get; set; }

	/// <summary>A value the engine computes per draw (<c>Source( Viewport )</c>, <c>Source( InvTextureDim )</c>), as written; null for none.</summary>
	public string Source { get; set; }

	/// <summary>The variable a texture-derived <see cref="Source"/> reads (<c>SourceArg( g_tColor )</c>); null for none.</summary>
	public string SourceArg { get; set; }
}
