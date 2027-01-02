using Sandbox;
using System;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

public enum ShadingModel
{
	[Icon( "light_mode" ), Description( "Use scene lighting. Connect Normal, Roughness and Metalness to control how the surface reflects light." )]
	Lit,

	[Icon( "dark_mode" ), Description( "Show the Albedo color without scene lighting or fog. Use this for displays and flat graphics." )]
	Unlit,

	[Icon( "auto_awesome" ), Description( "Expose custom lighting, compositing, subsurface, transmission, bent normals and a second specular lobe. Connect a socket to enable its feature." )]
	Advanced
}

public enum BlendMode
{
	[Icon( "circle" ), Description( "Draw a solid surface that hides what is behind it. Use this for materials such as wood or metal." )]
	Opaque,

	[Icon( "texture" ), Description( "Cut out pixels below the material's opacity threshold (0.5 by default). Use this for leaves or fences." )]
	Masked,

	[Icon( "opacity" ), Description( "Blend the surface with the scene behind it. Connect Opacity to control how much shows through." )]
	Translucent
}

public enum RenderFace
{
	[Icon( "tune" ), Description( "Let each material choose whether to render backfaces." )]
	Dynamic,

	[Icon( "crop_square" ), Description( "Draw only front-facing triangles." )]
	Front,

	[Icon( "layers" ), Description( "Draw both sides of every triangle. Useful for leaves, cloth and thin surfaces." )]
	Both
}

/// <summary>Rendering options captured together before a preview or final compile starts.</summary>
internal readonly record struct SurfaceSettings( NodeDomain Domain, ShadingModel Shading, BlendMode Blend, RenderFace Faces = RenderFace.Dynamic );

/// <summary>Editable document fields. A null enum denotes an unrecognized import, distinct from an explicit repair to the default.</summary>
internal readonly record struct GraphOptions( ShadingModel? Shading, BlendMode? Blend, string Model, string MenuCategory = null, string FunctionName = null, RenderFace? Faces = null, string FunctionDescription = null );

internal sealed partial class GraphDocument
{
	private readonly GraphOptions importedOptions;
	private readonly AssetDomain assetDomain;
	internal GraphOptions Options { get; private set; }
	public (string Name, string Description) FunctionInfo => (FunctionName, FunctionDescription);
	public bool IsSubgraph { get; }
	public bool UsesLegacyTextureKeys { get; }
	public NodeDomain Domain => assetDomain switch
	{
		AssetDomain.Sky => NodeDomain.Sky,
		AssetDomain.PostProcess => NodeDomain.PostProcess,
		_ => BlendMode == BlendMode.Translucent ? NodeDomain.Translucent : NodeDomain.OpaqueOrMasked
	};
	internal string DomainName => IsSubgraph ? "Function" : assetDomain.ToString();
	public SurfaceSettings Surface => new( Domain, Domain == NodeDomain.Sky ? ShadingModel.Unlit : ShadingModel, BlendMode, RenderFace );

	// Only a viewport needs the theme and imported scene colors. Headless compiles skip both.
	private PreviewState? preview;
	private PreviewState originalPreview;
	internal event Action<PreviewState, PreviewState?> PreviewSettingsChanged;
	internal PreviewState Preview
	{
		get
		{
			if ( preview is {} state ) return state;
			originalPreview = PreviewState.Read( Settings, Color.FromBytes( 26, 26, 26 ) );
			preview = originalPreview;
			return originalPreview;
		}
	}

	internal void ApplyPreview( PreviewState state )
	{
		var previous = preview;
		preview = state;
		PreviewSettingsChanged?.Invoke( state, previous );
	}

	internal string FunctionName
	{
		get => Options.FunctionName;
		set => History.SetOptions( this, Options with { FunctionName = string.IsNullOrWhiteSpace( value ) ? null : value.Trim() } );
	}

	internal string FunctionDescription
	{
		get => Options.FunctionDescription;
		set => History.SetOptions( this, Options with { FunctionDescription = string.IsNullOrWhiteSpace( value ) ? null : value } );
	}

	internal string MenuCategory
	{
		get => Options.MenuCategory;
		set => History.SetOptions( this, Options with { MenuCategory = string.IsNullOrWhiteSpace( value ) ? null : value.Trim() } );
	}

	internal string PreviewModel
	{
		get => Options.Model;
		set => History.SetOptions( this, Options with { Model = value } );
	}

	internal bool CanCreateMaterial => MaterialOutput?.Kind == "Result" && Domain != NodeDomain.PostProcess;
	internal bool HasSurfaceSettings => CanCreateMaterial && Domain != NodeDomain.Sky;

	public ShadingModel ShadingModel => Options.Shading ?? ShadingModel.Lit;

	// Keep the authored mode so removing the last Scene Color restores it, even after saving.
	private int sceneColorCount;
	internal bool RequiresTranslucency => sceneColorCount > 0 && assetDomain == AssetDomain.Surface && !IsSubgraph;
	public BlendMode BlendMode => RequiresTranslucency ? BlendMode.Translucent : Options.Blend ?? BlendMode.Opaque;

	public RenderFace RenderFace => Options.Faces ?? RenderFace.Dynamic;

	internal void SetSurface( ShadingModel? shading = null, BlendMode? blend = null, RenderFace? faces = null )
	{
		if ( shading == null && blend == null && faces == null ) return;
		if ( !HasSurfaceSettings )
			throw new InvalidOperationException( "Choose a surface graph to change its material settings." );
		if ( shading.HasValue && !Enum.IsDefined( shading.Value ) ) throw new ArgumentOutOfRangeException( nameof(shading) );
		if ( blend.HasValue && !Enum.IsDefined( blend.Value ) ) throw new ArgumentOutOfRangeException( nameof(blend) );
		if ( faces.HasValue && !Enum.IsDefined( faces.Value ) ) throw new ArgumentOutOfRangeException( nameof(faces) );
		if ( RequiresTranslucency && blend.HasValue )
		{
			if ( blend != BlendMode.Translucent ) throw new ArgumentException( "Scene Color requires a translucent surface." );
			blend = null;
		}
		var nextShading = shading ?? ShadingModel;
		var nextBlend = blend ?? BlendMode;
		var enablesLighting = nextShading != ShadingModel.Unlit && nextShading != ShadingModel;
		if ( nextBlend != BlendMode.Translucent && (BlendMode == BlendMode.Translucent || enablesLighting) )
		{
			ScanDependencies( MaterialOutput );
			if ( (upstreamDomains & NodeDomain.OpaqueOrMasked) == 0 )
			{
				var material = MaterialInputs.For( NodeDomain.OpaqueOrMasked, nextShading );
				CheckInputs( MaterialOutput, material.Inputs, NodeDomain.OpaqueOrMasked, vertex: false );
			}
		}
		History.SetOptions( this, Options with { Shading = shading ?? Options.Shading, Blend = blend ?? Options.Blend, Faces = faces ?? Options.Faces } );
	}

	internal void ApplyOptions( GraphOptions value )
	{
		var previous = Options;
		Options = value;
		if ( value.Shading != previous.Shading || value.Blend != previous.Blend )
		{
			InvalidateConnectionTypes();
			History.MarkShaderChanged();
		}
		if ( value.Faces != previous.Faces ) History.MarkShaderChanged();
		if ( value.FunctionName != previous.FunctionName || value.FunctionDescription != previous.FunctionDescription )
		{
			ownInterface = null;
			InterfaceRevision++;
		}
		if ( value.Model != previous.Model ) PreviewModelChanged?.Invoke( value.Model );
	}
}

/// <summary>Imported preview fields are left intact until a changed value needs to be saved.</summary>
internal readonly record struct PreviewState( bool ShowGround, bool ShowSkybox, bool EnableShadows,
	bool RenderBackfaces, Color BackgroundColor, Color Tint, Color SunColor, Color AmbientColor )
{
	internal static PreviewState Read( JsonObject asset, Color background )
	{
		var data = asset["PreviewSettings"] as JsonObject;
		bool Flag( string key, bool fallback = false ) =>
			data?[key] is JsonValue value && value.TryGetValue<bool>( out var enabled ) ? enabled : fallback;

		return new( Flag( nameof(ShowGround) ), Flag( nameof(ShowSkybox) ),
			Flag( nameof(EnableShadows), true ), Flag( nameof(RenderBackfaces) ),
			GraphNumbers.ReadColor( data?[nameof(BackgroundColor)] ) ?? background, GraphNumbers.ReadColor( data?[nameof(Tint)] ) ?? Color.White,
			GraphNumbers.ReadColor( data?[nameof(SunColor)] ) ?? Color.White,
			GraphNumbers.ReadColor( data?[nameof(AmbientColor)] ) ?? new Color( 0.18f, 0.18f, 0.18f ) );
	}

	internal JsonObject Write( JsonNode source, PreviewState original )
	{
		var data = (source as JsonObject)?.DeepClone().AsObject() ?? new();
		if ( ShowGround != original.ShowGround ) data[nameof(ShowGround)] = ShowGround;
		if ( ShowSkybox != original.ShowSkybox ) data[nameof(ShowSkybox)] = ShowSkybox;
		if ( EnableShadows != original.EnableShadows ) data[nameof(EnableShadows)] = EnableShadows;
		if ( RenderBackfaces != original.RenderBackfaces ) data[nameof(RenderBackfaces)] = RenderBackfaces;
		if ( BackgroundColor != original.BackgroundColor ) data[nameof(BackgroundColor)] = GraphNumbers.FormatColor( BackgroundColor );
		if ( SunColor != original.SunColor ) data[nameof(SunColor)] = GraphNumbers.FormatColor( SunColor );
		if ( AmbientColor != original.AmbientColor ) data[nameof(AmbientColor)] = GraphNumbers.FormatColor( AmbientColor );
		if ( Tint != original.Tint ) data[nameof(Tint)] = GraphNumbers.FormatColor( Tint );
		return data;
	}
}
