using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static Sandbox.ModelRenderer;

namespace Sandbox;

/// <summary>
/// A single fragment of an <see cref="AggregateRenderer"/>, as stored in the scene. Its position in
/// the list is the draw call it draws. Bounds are in the fragment's local coordinate space.
/// </summary>
[method: JsonConstructor]
public readonly record struct AggregateFragmentInfo( BBox Bounds )
{
	/// <summary>
	/// Original fragment transform relative to this renderer.
	/// </summary>
	[JsonIgnore]
	public Transform LocalTransform { get; init; } = Transform.Zero;

	/// <summary>
	/// <see cref="LocalTransform"/> as saved: left out when it's exactly identity, which nearly every fragment's is.
	/// A large scene has hundreds of thousands of them, all sent to joining clients. Not ==, which is approximate.
	/// </summary>
	[JsonInclude, JsonPropertyName( nameof( LocalTransform ) ), JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
	internal Transform? SavedLocalTransform
	{
		get => LocalTransform.Equals( Transform.Zero ) ? null : LocalTransform;
		init => LocalTransform = value ?? Transform.Zero;
	}
}

/// <summary>
/// Draws compiled geometry. Each draw call is drawn and culled as a fragment, transformed with
/// this object and its fragment's local transform, and submitted together as a single indirect draw.
/// </summary>
[Hide]
[Title( "Aggregate Renderer" )]
[Category( "Rendering" )]
[Icon( "dynamic_feed" )]
public sealed class AggregateRenderer : Renderer, Component.ExecuteInEditor, IHasModel
{
	public static int MaxFragments => SceneAggregateObject.MaxFragments;

	/// <summary>
	/// Baked at compile time - one model per material, one draw call per fragment.
	/// </summary>
	[Property, Hide]
	public Model Model
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;

			if ( Active ) Rebuild();
		}
	}

	/// <summary>
	/// Baked at compile time - one entry per draw call of <see cref="Model"/>.
	/// </summary>
	[Property, Hide]
	public List<AggregateFragmentInfo> Fragments { get; set; } = new();

	// TODO: Move ShadowRenderType out of ModelRenderer so other renderers can use it without depending on ModelRenderer.
	[Title( "Cast Shadows" ), Property, Category( "Lighting" )]
	public ShadowRenderType RenderType
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			OnRenderOptionsChanged();
		}
	} = ShadowRenderType.On;

	[Obsolete( "Use RenderType instead." ), JsonIgnore]
	public bool CastShadows
	{
		get => RenderType != ShadowRenderType.Off;
		set
		{
			if ( value != CastShadows ) RenderType = value ? ShadowRenderType.On : ShadowRenderType.Off;
		}
	}

	public override int ComponentVersion => 1;

	[Expose, JsonUpgrader( typeof( AggregateRenderer ), 1 )]
	static void Upgrader_v1( JsonObject obj )
	{
		if ( obj.Remove( "CastShadows", out var cast ) && !obj.ContainsKey( "RenderType" ) )
			obj["RenderType"] = cast.GetValue<bool>() ? nameof( ShadowRenderType.On ) : nameof( ShadowRenderType.Off );
	}

	/// <summary>
	/// Multiplied with the material. One tint covers the whole aggregate, so geometry is only baked
	/// together when it shares a tint.
	/// </summary>
	[Property]
	public Color Tint
	{
		get;
		set
		{
			field = value;

			if ( _aggregate.IsValid() ) _aggregate.ColorTint = value;
		}
	} = Color.White;

	/// <summary>
	/// Set at compile time - the model has coordinates in the scene's <see cref="Scene.Lightmap"/>.
	/// </summary>
	[Property, Hide]
	public bool Lightmapped { get; set { field = value; UpdateLightmap(); } }

	/// <summary>The baked probe volume shared by the fragments, or zero if unassigned.</summary>
	[Property, Hide]
	public int LightProbeHandshake
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			if ( Active ) Rebuild();
		}
	}

	SceneAggregateObject _aggregate;

	internal void UpdateLightmap()
	{
		if ( !_aggregate.IsValid() ) return;

		_aggregate.SetLightmap( Lightmapped ? Scene?.Lightmap?.VisibleTextures : null );
	}

	protected override void OnEnabled()
	{
		Transform.OnTransformChanged += Rebuild;
		Rebuild();
	}

	protected override void OnDisabled()
	{
		Transform.OnTransformChanged -= Rebuild;
		BackupRenderAttributes( _aggregate?.Attributes );
		_aggregate?.Delete();
		_aggregate = null;
	}

	protected override void OnTagsChanged()
	{
		base.OnTagsChanged();

		_aggregate?.Tags.SetFrom( Tags );
	}

	void Rebuild()
	{
		BackupRenderAttributes( _aggregate?.Attributes );
		_aggregate?.Delete();
		_aggregate = null;

		if ( Model is null || Fragments is null || Fragments.Count == 0 )
			return;

		var fragments = new AggregateFragment[Fragments.Count];
		var transform = Transform.InterpolatedWorld;

		for ( int i = 0; i < fragments.Length; i++ )
		{
			var fragmentTransform = transform.ToWorld( Fragments[i].LocalTransform );
			var bounds = Fragments[i].Bounds.Transform( fragmentTransform );

			fragments[i] = new AggregateFragment
			{
				Transform = fragmentTransform,
				BoundsMin = bounds.Mins,
				BoundsMax = bounds.Maxs,
				Tint = Color.White,
				DrawDescriptorIndex = i
			};
		}

		// An aggregate is only buildable from the compiler's own output. A model that's since been
		// recompiled into something else shouldn't take the scene load down with it.
		try
		{
			_aggregate = new SceneAggregateObject( Scene.SceneWorld, Model, fragments, castShadows: true ) { LightProbeHandshake = LightProbeHandshake };
		}
		catch ( ArgumentException e )
		{
			Log.Warning( $"Can't draw {Model.ResourcePath} as an aggregate: {e.Message}" );
			return;
		}

		_aggregate.Tags.SetFrom( Tags );
		_aggregate.ColorTint = Tint;
		OnSceneObjectCreated( _aggregate );
		OnRenderOptionsChanged();
		UpdateLightmap();
	}

	protected override void OnRenderOptionsChanged()
	{
		if ( !_aggregate.IsValid() ) return;
		RenderOptions.Apply( _aggregate );
		_aggregate.Flags.SetFlag( Rendering.SceneObjectFlags.CastShadowsEnabled, RenderType != ShadowRenderType.Off );
		_aggregate.Flags.CastShadowsTwoSided = RenderType == ShadowRenderType.TwoSided;
		if ( RenderType == ShadowRenderType.ShadowsOnly ) _aggregate.Flags.ExcludeGameLayer = true;
	}

	/// <summary>
	/// Retire the old aggregate and rebuild from the new model. Native code retains the old mesh
	/// allocation until any already submitted draws have finished.
	/// </summary>
	void IHasModel.OnModelReloaded()
	{
		if ( Active ) Rebuild();
	}
}
