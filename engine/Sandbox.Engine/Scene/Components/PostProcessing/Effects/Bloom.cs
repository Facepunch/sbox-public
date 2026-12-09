using System;
using Sandbox.Rendering;
namespace Sandbox;

using System.Text.Json.Nodes;

/// <summary>
/// Applies a bloom effect to the camera
/// </summary>
[Title( "Bloom" )]
[Category( "Post Processing" )]
[Icon( "exposure" )]
public class Bloom : BasePostProcess<Bloom>
{
	[ConVar( "r_bloom", ConVarFlags.Saved, Help = "Enable or disable bloom effect." )]
	internal static bool UserEnabled { get; set; } = true;

	[Property] public SceneCamera.BloomAccessor.BloomMode Mode { get; set; }

	[Range( 0, 10 )]
	[Property] public float Strength { get; set; } = 1.0f;

	[Range( 0, 2 )]
	[Property] public float Threshold { get; set; } = 1.0f;

	/// <summary>
	/// Controls the width of the smooth transition around <see cref="Threshold"/>.
	/// 0 gives a hard cutoff; 1 gives the widest soft knee.
	/// </summary>
	[Range( 0, 1 )]
	[Property] public float SoftKnee { get; set; } = 0.5f;

	/// <summary>
	/// Controls the spread/radius of the bloom halo (0 = tight core, 1 = wide veil).
	/// Normalized across resolutions so bloom keeps a consistent screen-space size.
	/// </summary>
	[Range( 0, 1 )]
	[Property] public float Scatter { get; set; } = 0.7f;

	[Property] public Color Tint { get; set; } = Color.White;

	/// <summary>
	/// Adjusts the saturation of the tinted bloom. Zero produces a grayscale glow and one preserves its color.
	/// </summary>
	[Range( 0, 5, clamped: false )]
	[Property] public float Saturation { get; set; } = 1.0f;

	/// <summary>
	/// No longer used, bloom filtering is fixed quality now.
	/// </summary>
	[Hide, Obsolete( "Bloom gamma is no longer used, this property has no effect." )]
	public float Gamma { get; set; } = 2.2f;

	public enum FilterMode
	{
		Bilinear = 0,
		Biquadratic = 1
	}

	/// <summary>
	/// No longer used, bloom filtering is fixed quality now.
	/// </summary>
	[Hide, Obsolete( "Bloom filtering is fixed quality now, this property has no effect." )]
	public FilterMode Filter { get; set; } = FilterMode.Bilinear;

	CommandList command = new CommandList( "Bloom" );

	private static readonly ComputeShader ShaderCs = new( "postprocess/postprocess_bloom_cs" );

	// Dynamic mip pyramid up to 9 levels (covers up to 8K down to ~8px on the shortest axis).
	// ReferenceUpsampleSteps = 6 matches 1080p (7 mips = 6 upsample steps).
	const int MaxMipCount = 9;
	const float ReferenceUpsampleSteps = 6.0f;
	static readonly string[] MipNames =
	[
		"BloomMip0", "BloomMip1", "BloomMip2", "BloomMip3", "BloomMip4",
		"BloomMip5", "BloomMip6", "BloomMip7", "BloomMip8"
	];

	[ThreadStatic]
	static RenderTarget[] _mipScratch;

	static readonly Action RunBloomChain = ExecuteBloomChain;

	internal static int CalculateMipCount( int width, int height )
	{
		int minDim = Math.Max( 1, Math.Min( width, height ) );
		int levels = (int)MathF.Round( MathF.Log2( Math.Max( minDim / 8.0f, 1.0f ) ) );
		return Math.Clamp( levels, 1, MaxMipCount );
	}

	internal static float CalculateEffectiveScatter( float scatter, int mipCount )
	{
		scatter = scatter.Clamp( 0.0f, 1.0f );
		if ( mipCount <= 1 || scatter <= 0.0f )
			return scatter;

		return MathF.Pow( scatter, ReferenceUpsampleSteps / (mipCount - 1) );
	}

	static void ExecuteBloomChain()
	{
		var colorTex = Graphics.Attributes.GetTexture( "ColorBuffer" );
		if ( colorTex is null )
			return;

		var vp = Graphics.Viewport.Size;
		int vpWidth = Math.Max( (int)vp.x, 1 );
		int vpHeight = Math.Max( (int)vp.y, 1 );

		int mipCount = CalculateMipCount( vpWidth, vpHeight );
		float scatter = Graphics.Attributes.GetFloat( "BloomScatter", 0.7f );
		Graphics.Attributes.Set( "Scatter", CalculateEffectiveScatter( scatter, mipCount ) );

		var mips = _mipScratch ??= new RenderTarget[MaxMipCount];
		try
		{
			int w = vpWidth;
			int h = vpHeight;
			for ( int i = 0; i < mipCount; i++ )
			{
				w = Math.Max( w / 2, 1 );
				h = Math.Max( h / 2, 1 );
				mips[i] = RenderTarget.GetTemporary( w, h, ImageFormat.RGBA16161616F, ImageFormat.None, targetName: MipNames[i] );
			}

			// Prefilter: sanitize + max-channel soft threshold + exposure-consistent Karis average, full res -> half res
			Graphics.Attributes.SetCombo( "D_STAGE", 0 );
			DispatchMip( colorTex, mips[0], mipCount == 1 ? ResourceState.PixelShaderResource : ResourceState.NonPixelShaderResource );

			// Progressive downsample chain
			Graphics.Attributes.SetCombo( "D_STAGE", 1 );
			for ( int i = 1; i < mipCount; i++ )
			{
				DispatchMip( mips[i - 1].ColorTarget, mips[i], ResourceState.NonPixelShaderResource );
			}

			// Upsample chain, tent filter blended with Scatter back into each level
			Graphics.Attributes.SetCombo( "D_STAGE", 2 );
			for ( int i = mipCount - 2; i >= 0; i-- )
			{
				DispatchMip( mips[i + 1].ColorTarget, mips[i], i == 0 ? ResourceState.PixelShaderResource : ResourceState.NonPixelShaderResource );
			}

			Graphics.Attributes.Set( "BloomTexture", mips[0].ColorTarget );
		}
		finally
		{
			Array.Clear( mips, 0, mipCount );
		}
	}

	static void DispatchMip( Texture input, RenderTarget output, ResourceState nextState )
	{
		Graphics.Attributes.Set( "InputTexture", input );
		Graphics.Attributes.Set( "BloomOut", output.ColorTarget );
		ShaderCs.DispatchWithAttributes( Graphics.Attributes, output.Width, output.Height, 1 );
		Graphics.ResourceBarrierTransition( output.ColorTarget, nextState );
	}

	/// <summary>
	/// Builds the bloom pyramid and blends its result into the camera image.
	/// </summary>
	public override void Render()
	{
		if ( !UserEnabled ) return;

		var strength = GetWeighted( x => x.Strength, 0 );
		if ( strength <= 0.0f )
			return;

		command.Reset();

		// Grab the current frame color once and reuse for compute + composite, no mips needed
		command.Attributes.GrabFrameTexture( "ColorBuffer" );

		command.Attributes.Set( "Threshold", GetWeighted( x => x.Threshold, 1.0f, onlyLerpBetweenVolumes: true ) );
		command.Attributes.Set( "SoftKnee", GetWeighted( x => x.SoftKnee, 0.5f, onlyLerpBetweenVolumes: true ).Clamp( 0.0f, 1.0f ) );
		command.Attributes.Set( "BloomScatter", GetWeighted( x => x.Scatter, 0.7f, onlyLerpBetweenVolumes: true ).Clamp( 0.0f, 1.0f ) );

		// Build the resolution-dependent bloom pyramid on the render thread
		command.AddAction( RunBloomChain );

		// Composite: the uber post pass samples BloomTexture and applies the selected mode, after these commands
		command.Attributes.Set( "CompositeMode", (int)GetDiscreteSettings().Mode );
		command.Attributes.Set( "BloomScale", strength * 0.5f );
		command.Attributes.Set( "Tint", GetWeighted( x => x.Tint, Color.White, onlyLerpBetweenVolumes: true ).ToLinear() );
		command.Attributes.Set( "BloomSaturation", GetWeighted( x => x.Saturation, 1.0f, onlyLerpBetweenVolumes: true ) );

		AddUberEffect( UberPostEffect.Bloom, Stage.BeforePostProcess, 100, "Bloom", prefix: command );
	}

	public override int ComponentVersion => 1;
	[Expose, JsonUpgrader( typeof( Bloom ), 1 )]
	static void Upgrader_v1( JsonObject obj )
	{
		// Our bloom has a wider range, remap existing ones to an acceptable range
		if ( obj.TryGetPropertyValue( "Threshold", out var frequency ) )
		{
			obj["Threshold"] = ((float)frequency / 2.0f) + 1.0f;
		}
	}
}
