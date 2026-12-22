using System.Text.Json.Nodes;
using static Sandbox.Component;

namespace Sandbox;

/// <summary>
/// Renders a model in the world
/// </summary>
[Title( "Model Renderer" )]
[Category( "Rendering" )]
[Icon( "free_breakfast" )]
[Alias( "ModelComponentMate", "ModelComponent" )]
public partial class ModelRenderer : Renderer, ExecuteInEditor, ITintable, IMaterialSetter, IHasBounds, IHasModel
{
	ulong _bodyGroups = ulong.MaxValue;

	[Property]
	public Model Model
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;

			if ( !GameObject.Flags.Contains( GameObjectFlags.Deserializing ) )
			{
				_bodyGroups = ulong.MaxValue;

				if ( field is not null && field.native.GetNumMeshGroups() > 0 )
				{
					_bodyGroups = field.native.GetDefaultMeshGroupMask();
				}
			}

			UpdateObject();
			OnModelChanged();
		}
	}

	Color _tint = "#FFFFFF";

	[Property]
	public Color Tint
	{
		get => _tint;
		set
		{
			if ( _tint == value ) return;
			_tint = value;

			if ( _sceneObject.IsValid() )
			{
				_sceneObject.ColorTint = Tint;
			}
		}
	}

	[Property]
	public bool CreateAttachments
	{
		get => _createAttachments;
		set
		{
			if ( _createAttachments == value ) return;
			_createAttachments = value;

			UpdateObject();
		}
	}

	[Property, Model.BodyGroupMask, ShowIf( nameof( HasBodyGroups ), true )]
	[DefaultValue( ulong.MaxValue )]
	public ulong BodyGroups
	{
		get => _bodyGroups;
		set
		{
			if ( _bodyGroups == value ) return;
			_bodyGroups = value;

			Update();
		}
	}

	internal static bool IsRoundedBodyGroupMask( JsonNode node )
	{
		// Old JSON writers rounded the maximum mask when they stored it as a double.
		return node is JsonValue mask
			&& ((mask.TryGetValue<decimal>( out var number ) && number == 18446744073709552000m)
				|| (mask.TryGetValue<string>( out var text ) && text == "18446744073709552000"));
	}

	public bool HasBodyGroups => Model?.Parts.All.Sum( x => x.Choices.Count ) > 1;

	[Property, Model.MaterialGroup, ShowIf( nameof( HasMaterialGroups ), true )]
	[DefaultValue( default )]
	public string MaterialGroup
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			Update();
		}
	}

	public bool HasMaterialGroups => Model?.MaterialGroupCount > 0 && MaterialOverride is null;

	[Title( "Cast Shadows" ), Property, Category( "Lighting" )]
	public ShadowRenderType RenderType
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			Update();
		}
	} = ShadowRenderType.On;

	private int? _lodOverride;

	/// <summary>
	/// Force a level of detail. Unset uses automatic LOD.
	/// </summary>
	[Property, Title( "LOD Override" )]
	public int? LodOverride
	{
		get => _lodOverride;
		set
		{
			if ( _lodOverride == value ) return;
			_lodOverride = value;

			if ( _sceneObject.IsValid() )
			{
				_sceneObject.LodOverride = _lodOverride ?? -1;
			}
		}
	}

	/// <summary>
	/// Set body group value by name
	/// </summary>
	public void SetBodyGroup( string name, int value )
	{
		if ( Model is null || Model.native.IsNull )
			return;

		int part = Model.Parts.IndexForName( name );
		if ( part < 0 ) return;

		SetBodyGroup( part, value );
	}

	/// <summary>
	/// Set body group value by name and choice
	/// </summary>
	public void SetBodyGroup( string name, string choice )
	{
		if ( Model is null || Model.native.IsNull ) return;

		var partIndex = Model.Parts.IndexForName( name );
		if ( partIndex < 0 ) return;

		var parts = Model.Parts;
		if ( partIndex >= parts.Count ) return;

		var choiceIndex = parts.All[partIndex].GetChoiceIndex( choice );
		if ( choiceIndex < 0 ) return;

		SetBodyGroup( partIndex, choiceIndex );
	}

	/// <summary>
	/// Set body group value by index
	/// </summary>
	public void SetBodyGroup( int part, int value )
	{
		if ( Model is null || Model.native.IsNull )
			return;

		BodyGroups = Model.Parts.Select( part, value, BodyGroups );
	}

	/// <summary>
	/// Get body group value by name
	/// </summary>
	public int GetBodyGroup( string name )
	{
		if ( Model is null || Model.native.IsNull )
			throw new ArgumentException( "Invalid Model" );

		return GetBodyGroup( Model.Parts.IndexForName( name ) );
	}

	/// <summary>
	/// Get body group value by index
	/// </summary>
	public int GetBodyGroup( int part )
	{
		if ( Model is null || Model.native.IsNull )
			throw new ArgumentException( "Invalid Model" );

		if ( part < 0 || part >= Model.Parts.Count )
			throw new ArgumentOutOfRangeException( nameof( part ) );

		return Model.Parts.ChoiceForMask( part, BodyGroups );
	}

	internal SceneObject _sceneObject;
	public SceneObject SceneObject => _sceneObject;

	Color ITintable.Color { get => Tint; set => Tint = value; }

	internal void OnModelReloaded()
	{
		if ( !Active ) return;

		UpdateObject();
		OnModelChanged();
	}

	internal Action ModelChanged;

	internal void OnModelChanged()
	{
		ModelChanged?.Invoke();
	}

	protected virtual void UpdateObject()
	{
		BuildAttachmentHierarchy();

		if ( !_sceneObject.IsValid() )
			return;

		var model = Model ?? Model.Load( "models/dev/box.vmdl" );

		// Lightmapped, it draws a copy of its geometry: one LOD of the body and material group it has
		var authored = UsesAuthoredLightmapUVs;
		var lightmapped = authored ? null : LightmapModel();

		_sceneObject.ColorTint = Tint;
		_sceneObject.Model = lightmapped ?? model;
		_sceneObject.MeshGroupMask = lightmapped is null ? BodyGroups : ulong.MaxValue;
		_sceneObject.Flags.CastShadows = RenderType != ShadowRenderType.Off;
		_sceneObject.Flags.CastShadowsTwoSided = RenderType == ShadowRenderType.TwoSided;
		_sceneObject.Flags.IsStatic = GameObject.IsStatic && !_hasActiveDeformations;
		_sceneObject.RenderingEnabled = model.HasRenderMeshes();

		if ( _lodOverride.HasValue )
			_sceneObject.LodOverride = lightmapped is null ? _lodOverride.Value : -1;

		RenderOptions.Apply( _sceneObject );

		if ( RenderType == ShadowRenderType.ShadowsOnly )
			_sceneObject.Flags.SetFlag( Rendering.SceneObjectFlags.ExcludeGameLayer, true );

		if ( HasMaterialGroups )
		{
			_sceneObject.SetMaterialOverride( null );
			if ( lightmapped is null ) _sceneObject.SetMaterialGroup( MaterialGroup );
		}
		else
		{
			_sceneObject.SetMaterialOverride( MaterialOverride );
		}

		var bake = authored ? Scene?.Lightmap : lightmapped is null ? null : Lightmap;
		_sceneObject.SetLightmap( bake?.VisibleTextures );
	}

	protected override void OnEnabled()
	{
		Assert.True( !_sceneObject.IsValid(), "_sceneObject should be null - disable wasn't called" );
		Assert.NotNull( Scene, "Scene should not be null" );

		var model = Model ?? Model.Load( "models/dev/box.vmdl" );

		_sceneObject = CreateSceneObject( model );
		OnSceneObjectCreated( _sceneObject );

		Transform.OnTransformChanged += OnTransformChanged;
	}

	internal override void OnSceneObjectCreated( SceneObject o )
	{
		base.OnSceneObjectCreated( o );

		if ( o.IsValid() )
		{
			o.Transform = WorldTransform;
			o.Component = this;
			o.Tags.SetFrom( GameObject.Tags );
		}

		ApplyMaterialOverrides();
		UpdateObject();
		OnTransformChanged();
	}

	internal override void OnDisabledInternal()
	{
		try
		{
			ClearAttachmentHierarchy();
		}
		finally
		{
			Transform.OnTransformChanged -= OnTransformChanged;

			// The backup would keep pointing at lightmap constants that go with the object
			_sceneObject?.SetLightmap();
			BackupRenderAttributes( _sceneObject?.CreatedAttributes );
			_sceneObject?.Delete();
			_sceneObject = null;
			ResetDeformations();
		}

		base.OnDisabledInternal();
	}

	private void OnTransformChanged()
	{
		if ( _sceneObject.IsValid() )
		{
			_sceneObject.Transform = Transform.InterpolatedWorld;
		}

		if ( _lightmapModel is not null && WorldScale != _lightmapSource.Item4 )
			UpdateObject();
	}

	/// <summary>
	/// Tags have been updated - lets update our scene object tags
	/// </summary>
	internal override void OnTagsUpdatedInternal()
	{
		base.OnTagsUpdatedInternal();

		if ( !_sceneObject.IsValid() ) return;

		_sceneObject.Tags.SetFrom( GameObject.Tags );
	}

	public enum ShadowRenderType
	{
		// Render the model with shadows
		[Icon( "wb_shade" )]
		On,
		// Render the model without shadows
		[Icon( "wb_twilight" )]
		Off,
		// Render ONLY the models shadows
		[Icon( "hide_source" )]
		[Title( "Shadows Only" )]
		ShadowsOnly,
		// Render the model with shadows cast from both sides of its faces, whatever its materials cull: for a model
		// built inside out (a room, a tunnel) or a single-sided wall, which would otherwise let light through
		[Icon( "flip" )]
		[Title( "Two Sided" )]
		TwoSided,
	}

	void Update()
	{
		UpdateObject();
		ApplyMaterialOverrides();
	}

	protected override void OnRenderOptionsChanged()
	{
		if ( _sceneObject.IsValid() )
		{
			RenderOptions.Apply( _sceneObject );
		}
	}

	public void SetMaterial( Material material, int triangle = -1 )
	{
		MaterialOverride = material;
	}

	/// <summary>
	/// The material drawn on a triangle, numbered as a render mesh trace numbers them (<see cref="SceneTraceResult.Triangle"/>):
	/// LOD 0's triangle draw calls, in order. That's the material the draw call the triangle is in is drawn with, after the
	/// material group, <see cref="MaterialOverride"/>, <see cref="Materials"/> and tagged overrides. Without a triangle,
	/// <see cref="MaterialOverride"/>.
	/// </summary>
	public Material GetMaterial( int triangle = -1 )
	{
		if ( triangle < 0 ) return MaterialOverride;

		// Without a model it draws the box, as in UpdateObject
		var model = Model ?? Model.Load( "models/dev/box.vmdl" );
		if ( !model.IsValid() || model.MeshInfo?.Meshes is not { } meshes ) return null;

		for ( int m = 0; m < meshes.Length; m++ )
		{
			if ( (meshes[m].LodMask & 1) == 0 ) continue;

			var calls = meshes[m].DrawCalls;
			for ( int d = 0; d < calls.Length; d++ )
			{
				if ( calls[d].PrimitiveType != (int)NativeEngine.RenderPrimitiveType.RENDER_PRIM_TRIANGLES ) continue;

				var triangles = calls[d].Indices / 3;
				if ( triangle >= triangles )
				{
					triangle -= triangles;
					continue;
				}

				return DrawnMaterial( model, m, d ) ?? MaterialOverride ?? calls[d].Material;
			}
		}

		return null;
	}

	/// <summary>
	/// The material the scene object draws one of the model's draw calls with. Null when it's disabled, or lightmapped without
	/// any draw of that draw call's material (its body group is off, or another LOD is drawn).
	/// </summary>
	Material DrawnMaterial( Model model, int mesh, int drawCall )
	{
		if ( !_sceneObject.IsValid() ) return null;

		if ( _lightmapModel is not null && _sceneObject.Model == _lightmapModel )
		{
			// The copy has a mesh of one draw call for each draw it was made from, of its own body groups and LOD. The material
			// group and overrides go by material, so any draw of the same one is drawn with the same material
			var source = model.MeshInfo.Meshes[mesh].DrawCalls[drawCall].Material;
			// Item1 is the list of draws the copy was built from
			mesh = Array.FindIndex( _lightmapKey.Item1, x => x.Material == source );
			drawCall = 0;
		}
		else if ( _sceneObject.Model != model )
		{
			return null;
		}

		var draws = new List<SceneObjectDraw>();
		_sceneObject.GetDraws( draws );
		foreach ( var draw in draws )
		{
			if ( draw.Mesh == mesh && draw.DrawCall == drawCall ) return draw.Material;
		}

		return null;
	}

	/// <summary>
	/// Copy everything from another renderer
	/// </summary>
	public override void CopyFrom( Renderer other )
	{
		base.CopyFrom( other );

		if ( other is ModelRenderer mr )
		{
			Model = mr.Model;
			Tint = mr.Tint;
			BodyGroups = mr.BodyGroups;
			MaterialGroup = mr.MaterialGroup;

			taggedMaterialOverrides = mr.taggedMaterialOverrides is not null ? new( mr.taggedMaterialOverrides ) : null;
			ApplyMaterialOverrides();
		}
	}

	void IHasModel.OnModelReloaded()
	{
		OnModelReloaded();
	}
}
