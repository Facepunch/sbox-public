using Sandbox.ShaderCompiler;

namespace Borealis.Backend;

/// <summary>Classifies a surface material's colour pass and optional depth pass by render state.</summary>
[Flags]
internal enum SurfacePassFamilies
{
	None = 0,

	/// <summary>Opaque colour (<c>Forward</c>).</summary>
	Forward = 1,

	/// <summary>Alpha-tested colour (<c>ForwardAlphaTest</c>, or <c>Forward</c> where a shader has none).</summary>
	ForwardAlphaTest = 2,

	/// <summary>Blended or translucent-layer colour (<c>ForwardTranslucent</c>).</summary>
	ForwardTranslucent = 4,

	/// <summary>Depth prepass and shadows of opaque materials (<c>Depth</c>).</summary>
	Depth = 8,

	/// <summary>Depth prepass and shadows of alpha-tested materials (<c>DepthAlphaTest</c>).</summary>
	DepthAlphaTest = 16,

	/// <summary>
	/// Dithered depth and shadows for translucent or non-depth-writing materials whose surface has a
	/// <c>ShadowOpacity</c> hook.
	/// </summary>
	DepthTranslucent = 32,
}

/// <summary>What a material is drawn on, as a model's draw call says (<see cref="SurfacePassNotes.Of"/>).</summary>
[Flags]
internal enum SurfaceDrawKinds
{
	None = 0,

	/// <summary>A static mesh: GPU-driven where the device draws that way (<c>*GpuDriven</c>), else CPU-driven.</summary>
	Static = 1,

	/// <summary>A static mesh with baked lightmaps (<c>*GpuDrivenLightmapped</c>, or <c>*Lightmapped</c> CPU-driven).</summary>
	StaticLightmapped = 2,

	/// <summary>A skinned mesh drawn from the vertex cache (<c>*Skinned</c>).</summary>
	Skinned = 4,

	/// <summary>A CPU-driven draw (one-weight skinned meshes, objects the GPU-driven path leaves, materials a game draws itself).</summary>
	Dynamic = 8,

	All = Static | StaticLightmapped | Skinned | Dynamic,
}

/// <summary>
/// Records one bit per render-state family and draw kind. Keeping the pairs distinct limits pipeline preparation to
/// combinations used by loaded materials.
/// </summary>
internal static class SurfacePassNotes
{
	const int Families = 6, Kinds = 4;

	/// <summary>Every pair.</summary>
	public const uint All = (1u << (Families * Kinds)) - 1;

	/// <summary>Selects the colour and depth families for this material using the same rules as scene draws.</summary>
	public static uint Of( SurfaceRenderState state, SurfaceDrawKinds kinds )
	{
		var colour = state.DrawsTranslucent ? SurfacePassFamilies.ForwardTranslucent : state.AlphaTest ? SurfacePassFamilies.ForwardAlphaTest : SurfacePassFamilies.Forward;
		var depth = !state.DepthWrite || state.Translucent ? SurfacePassFamilies.DepthTranslucent : state.AlphaTest ? SurfacePassFamilies.DepthAlphaTest : SurfacePassFamilies.Depth;
		return Pairs( colour | depth, kinds );
	}

	static uint Pairs( SurfacePassFamilies families, SurfaceDrawKinds kinds )
	{
		uint notes = 0;
		for ( int f = 0; f < Families; f++ )
		{
			if ( ((int)families & (1 << f)) == 0 ) continue;
			for ( int k = 0; k < Kinds; k++ )
			{
				if ( ((int)kinds & (1 << k)) != 0 ) notes |= 1u << (f * Kinds + k);
			}
		}

		return notes;
	}

	/// <summary>The kind of draw a pass is for, by its name: GPU-driven passes static, skinned ones skinned, the rest CPU-driven.</summary>
	public static SurfaceDrawKinds KindOf( string pass ) =>
		pass.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) ? (pass.Contains( ShaderPasses.Lightmapped, StringComparison.Ordinal ) ? SurfaceDrawKinds.StaticLightmapped : SurfaceDrawKinds.Static)
		: pass.Contains( ShaderPasses.Skinned, StringComparison.Ordinal ) ? SurfaceDrawKinds.Skinned : SurfaceDrawKinds.Dynamic;

	/// <summary>
	/// Resolves recorded family and draw-kind pairs to passes available on the device. Static draws can fall back to
	/// CPU-driven passes and lightmapped draws to unlightmapped passes. Skinned draws require a skinned pass.
	/// </summary>
	public static List<(SurfaceProgram.PassObjects Pass, SurfacePassFamilies Family)> Resolve( uint notes, SurfaceProgram program, bool gpuDriven )
	{
		var found = new List<(SurfaceProgram.PassObjects, SurfacePassFamilies)>();
		for ( int f = 0; f < Families; f++ )
		{
			for ( int k = 0; k < Kinds; k++ )
			{
				if ( (notes & (1u << (f * Kinds + k))) == 0 ) continue;
				var family = (SurfacePassFamilies)(1 << f);
				var pass = Pass( program, family, (SurfaceDrawKinds)(1 << k), gpuDriven );
				if ( pass is not null && !found.Contains( (pass, family) ) ) found.Add( (pass, family) );
			}
		}

		return found;
	}

	static SurfaceProgram.PassObjects Pass( SurfaceProgram program, SurfacePassFamilies family, SurfaceDrawKinds kind, bool gpuDriven )
	{
		if ( family == SurfacePassFamilies.DepthTranslucent ) return kind == SurfaceDrawKinds.Skinned ? program.Pass( BackendContext.DepthTranslucentPass + ShaderPasses.Skinned )
			: (kind == SurfaceDrawKinds.StaticLightmapped ? program.Pass( BackendContext.DepthTranslucentPass + ShaderPasses.Lightmapped ) : null) ?? program.Pass( BackendContext.DepthTranslucentPass );

		var noColor = family is SurfacePassFamilies.Depth or SurfacePassFamilies.DepthAlphaTest;
		var alphaTest = family is SurfacePassFamilies.ForwardAlphaTest or SurfacePassFamilies.DepthAlphaTest;
		var lightmapped = kind == SurfaceDrawKinds.StaticLightmapped;
		if ( gpuDriven && kind is SurfaceDrawKinds.Static or SurfaceDrawKinds.StaticLightmapped && program.GpuDrivenPass( noColor, alphaTest, lightmapped, family == SurfacePassFamilies.ForwardTranslucent ) is { } driven ) return driven;

		var name = family switch
		{
			SurfacePassFamilies.Depth => ShaderPasses.Depth,
			SurfacePassFamilies.DepthAlphaTest => ShaderPasses.DepthAlphaTest,
			SurfacePassFamilies.ForwardTranslucent => ShaderPasses.Forward + "Translucent",
			SurfacePassFamilies.ForwardAlphaTest when program.Pass( ShaderPasses.Forward + "AlphaTest" ) is not null => ShaderPasses.Forward + "AlphaTest",
			_ => ShaderPasses.Forward,
		};

		if ( kind == SurfaceDrawKinds.Skinned ) return program.Pass( name + ShaderPasses.Skinned );
		return (lightmapped ? program.Pass( name + ShaderPasses.Lightmapped ) : null) ?? program.Pass( name );
	}
}
