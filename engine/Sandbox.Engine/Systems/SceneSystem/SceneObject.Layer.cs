using NativeEngine;

namespace Sandbox;

//
// garry:
//
// I decided to keep this seperate from SceneLayerType because that was implemented
// when I had no idea what was going on.. SceneLayerType kind of serves to tell a manual
// rendering sceneobject that we're rendering a shadow layer etc..
//

/// <summary>
/// SceneObjects can be rendered on layers other than the main game layer.
/// This is useful if, for example, you want to render on top of everything without
/// applying post processing.
/// </summary>
public enum SceneRenderLayer
{
	/// <summary>
	/// Draw wherever makes sense based on the flags, default behaviour
	/// </summary>
	Default,

	/// <summary>
	/// Layer drawn on top of everything else - with altered depth
	/// </summary>
	ViewModel = 10,

	/// <summary>
	/// Overlay - after post processing - but still with the scene's depth
	/// </summary>
	OverlayWithDepth = 20,

	/// <summary>
	/// Overlay - after post processing - without depth (draw over)
	/// </summary>
	OverlayWithoutDepth = 30,

	ToolOverlay = 40,
	ToolScreenOverlay = 50,

	/// <summary>
	/// Opaque water surface: drawn by the water layer, which provides the refraction textures to its shader.
	/// </summary>
	Water = 60
}


internal static class SceneRenderLayerHelper
{
	/// <summary>Token string of the water layer, shared with SceneObject.WaterMatch.</summary>
	public const string WaterToken = "WaterLayer";

	/// <summary>
	/// Internally we don't pass these enums, they're just string tokens.
	/// No need to expose the actual string tokens to people unless we expose the render pipeline fully to them.
	/// </summary>
	public static Dictionary<SceneRenderLayer, string> Names = new Dictionary<SceneRenderLayer, string>()
	{
		{ SceneRenderLayer.ViewModel, "viewmodel" },
		{ SceneRenderLayer.OverlayWithDepth, "OverlayWithDepth" },
		{ SceneRenderLayer.OverlayWithoutDepth, "OverlayWithoutDepth" },
		{ SceneRenderLayer.ToolOverlay, "ToolOverlay" },
		{ SceneRenderLayer.ToolScreenOverlay, "ToolScreenOverlay" },
		{ SceneRenderLayer.Water, WaterToken }
	};
}


public partial class SceneObject
{

	SceneRenderLayer _renderLayer;
	uint? _layerMatch;

	/// <summary>
	/// The layer match id as a string token (<c>CSceneObject::m_nLayerMatchID</c>): set with <see cref="RenderLayer"/>, or read
	/// once from native for an object native code made.
	/// </summary>
	internal uint LayerMatchToken => _layerMatch ??= 0;

	/// <summary>
	/// For a layer to draw this object, the target layer must match (or be unset)
	/// and the flags must match
	/// </summary>
	public SceneRenderLayer RenderLayer
	{
		get => _renderLayer;
		set
		{
			if ( value == _renderLayer )
				return;

			// if not found or default we'll set it to default
			if ( !SceneRenderLayerHelper.Names.TryGetValue( value, out var layer ) )
			{
				_renderLayer = SceneRenderLayer.Default;
				SetLayerMatch( null );
				NotifyChanged( Rendering.SceneObjectChange.Flags );
				return;
			}

			_renderLayer = value;
			SetLayerMatch( layer );

			// The layers that take it changed, as a flag changing does
			NotifyChanged( Rendering.SceneObjectChange.Flags );
		}
	}

	void SetLayerMatch( StringToken token )
	{
		ThrowIfDeleted( "SetLayerMatchID" );
		_layerMatch = token.Value;
	}

	static readonly StringToken LightGroupName = new( "LightGroup" );
	static readonly StringToken RenderOrderName = new( "RenderOrder" );


	/// <summary>
	/// The light group the object is lit by (its <c>LightGroup</c> attribute, as <c>CSceneObject::GetIntValue</c> reads it).
	/// </summary>
	internal int LightGroup => ObjectInt( LightGroupName );

	/// <summary>
	/// The order a static overlay draws in (its <c>RenderOrder</c> attribute).
	/// </summary>
	internal int RenderOrder => ObjectInt( RenderOrderName );

	/// <summary>An integer attribute of the object's: the managed set's value, else 0.</summary>
	int ObjectInt( StringToken name )
	{
		if ( _attributes?.Managed?.GetFloats( name ) is { Length: > 0 } value ) return (int)value[0];
		return 0;
	}


}
