using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static Sandbox.Component;
using static Sandbox.ModelRenderer;

namespace Sandbox;

/// <summary>
/// An editable polygon mesh with collision
/// </summary>
[Hide, Expose]
public sealed partial class MeshComponent : Collider, ExecuteInEditor, ITintable, IMaterialSetter
{
	[Expose]
	public enum CollisionType
	{
		None,
		Mesh,
		Hull,
		Sphere = 4,
		Capsule
	}

	[Property, Hide]
	public PolygonMesh Mesh
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;

			RebuildMesh();
		}
	}

	/// <summary>Authoring settings follow the component through saves, duplication and undo.</summary>
	[Expose, Property, Hide]
	internal EditorData MeshEditorData;

	internal struct EditorData : IJsonPopulator
	{
		internal JsonObject Value;

		readonly JsonNode IJsonPopulator.Serialize() => Value?.DeepClone();

		void IJsonPopulator.Deserialize( JsonNode node )
		{
			if ( Application.IsEditor && !Json.IsScriptDeserializationDisabled && Game.ActiveScene is { IsEditor: true } or PrefabCacheScene )
				Value = node?.DeepClone() as JsonObject;
		}
	}

	[Property, Order( 1 )]
	public CollisionType Collision
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;

			UpdateMesh();
		}
	} = CollisionType.Mesh;

	[Property, Title( "Tint" ), Order( 2 )]
	public Color Color
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;

			_sceneObject?.ColorTint = Color;
			if ( _preview is not null )
			{
				foreach ( var part in _preview )
					if ( part is not null ) part.ColorTint = Color;
			}
		}
	} = Color.White;

	[Property, Order( 3 )]
	public float SmoothingAngle
	{
		get;
		set
		{
			if ( field == value )
				return;

			field = value;
			Mesh?.SetSmoothingAngle( field );
		}
	}

	/// <summary>
	/// Scene object tag for Hide In Game meshes in the editor, excluded from envmap and indirect light volume bakes.
	/// </summary>
	internal const string HideInGameTag = "hide_in_game";

	[Property, Order( 4 )]
	public bool HideInGame
	{
		get;
		set
		{
			if ( field == value )
				return;

			field = value;

			if ( Scene.IsEditor )
			{
				UpdateSceneObjectTags();
				return;
			}

			if ( HideInGame )
			{
				DeleteSceneObject();
			}
			else if ( !_sceneObject.IsValid() && Model is not null )
			{
				_sceneObject = new SceneObject( Scene.SceneWorld, RenderModel, WorldTransform );
				UpdateSceneObject();
			}
		}
	}

	[Title( "Cast Shadows" ), Property, Category( "Lighting" )]
	public ShadowRenderType RenderType
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;
			if ( _sceneObject.IsValid() ) UpdateRenderFlags();
		}
	} = ShadowRenderType.On;

	/// <summary>Draw order for overlapping overlay surfaces.</summary>
	[Property, Category( "Rendering" )]
	public int RenderOrder
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			if ( _sceneObject.IsValid() )
				_sceneObject.Attributes.Set( "RenderOrder", value );
		}
	}

	[JsonIgnore, Hide]
	public Model Model { get; private set; }

	Model RenderModel => _paintedModel ?? Model;
	Model _paintedModel;
	RealTimeUntil _nextPaintPreview;
	PolygonMesh.Preview[] _preview;
	bool _previewActive;

	Borealis.GpuMesh _previousGeometry;
	Borealis.GpuMesh RenderGeometry => (_sceneObject?.RenderObject as Borealis.MeshObject)?.Mesh?.Geometry;

	bool CanPreview => _sceneObject.IsValid() && _sceneObject.World.Render?.OnDevice == true;

	void ShowPreview( PolygonMesh mesh, bool committed = false )
	{
		mesh.UpdatePreview( _sceneObject, ref _preview );
		_previewActive = !committed;
		UpdateRenderFlags();
	}

	void DeletePreview()
	{
		if ( _preview is null ) return;
		foreach ( var part in _preview )
			part?.Delete();
		_preview = null;
		_previousGeometry = null;
		_previewActive = false;
	}

	public override bool IsConcave => Collision == CollisionType.Mesh;

	bool Hidden => !Scene.IsEditor && HideInGame;

	SceneObject _sceneObject;
	PolygonMesh _builtMesh;
	CollisionType _builtCollision;

	public void SetMaterial( Material material, int triangle )
	{
		if ( Mesh is null ) return;

		var face = Mesh.TriangleToFace( triangle );
		if ( !face.IsValid ) return;

		Mesh.SetFaceMaterial( face, material );
	}

	public Material GetMaterial( int triangle )
	{
		if ( Mesh is null ) return default;

		var face = Mesh.TriangleToFace( triangle );
		return Mesh.GetFaceMaterial( face );
	}

	internal override void OnEnabledInternal()
	{
		GameObject.Tags.Add( "world" );

		// Mesh needs to build before collider.
		RebuildRenderMesh();

		base.OnEnabledInternal();
	}

	protected override void OnDisabled()
	{
		base.OnDisabled();

		DeleteSceneObject();
	}

	void DeleteSceneObject()
	{
		DeletePreview();
		DeleteEditorRenderData();

		if ( !_sceneObject.IsValid() ) return;

		_sceneObject.RenderingEnabled = false;
		_sceneObject.Delete();
		_sceneObject = null;
	}

	// Off the update list in play: a mesh edits only in the editor, and the collision setter rebuilds itself. A map has thousands
	internal override bool UpdatesIn( Scene scene ) => scene.IsEditor;

	protected override void OnUpdate()
	{
		base.OnUpdate();

		if ( _preview is not null && !_previewActive && RenderGeometry is { } geometry && geometry != _previousGeometry )
		{
			DeletePreview();
			UpdateRenderFlags();
		}

		UpdateMesh();
	}

	public void RebuildMesh()
	{
		if ( Scene?.IsEditor != true ) return;

		UpdateMesh( immediate: true );
	}

	void UpdateMesh( bool immediate = false )
	{
		// In game only a collision type change does anything, and this runs every frame for every mesh
		var editor = Scene?.IsEditor == true;
		if ( !editor && (_builtMesh is null || _builtCollision == Collision) ) return;

		var mesh = Mesh;
		var preview = editor && EditorRenderFlags.HasFlag( MeshRenderFlags.Preview );
		var current = preview ? _editorMesh : _builtMesh;
		var rebuild = (editor && (current != mesh || mesh?.IsDirty == true)) || mesh?.IsLightmapDirty == true;
		var collision = !rebuild && _builtMesh is not null && _builtCollision != Collision;
		var vertexData = !rebuild && !collision && editor && mesh?.IsVertexDataDirty == true;

		// Nearly every frame there is nothing to do, and the body check below is a cache miss per mesh
		if ( !rebuild && !collision && !vertexData ) return;
		if ( !Active || !PhysicsBody.IsValid() ) return;

		if ( preview && mesh is not null && CanPreview )
		{
			mesh.SetSmoothingAngle( SmoothingAngle );
			if ( mesh.NeedsRenderUpdate || (mesh != _builtMesh && !mesh.HasPreviewBuffers) )
			{
				mesh.BuildRenderMeshes();
				mesh.HasPreviewBuffers = true;
			}
			ShowPreview( mesh );
			UpdateEditorRenderData();
			return;
		}

		if ( rebuild )
		{
			RebuildRenderMesh();
		}
		else if ( collision )
		{
			SetModel( _builtMesh.CreateModel( Collision ) );
		}
		else
		{
			if ( mesh.HasGeometryEdits && CanPreview )
			{
				if ( !_previewActive ) ShowPreview( mesh );

				mesh.UpdateVertexData( Model, _preview );
				UpdateEditorRenderData( positionsChanged: true );
				return;
			}

			// Publishing a vertex preview creates a render model. Coalesce fast brush
			// updates without dropping dirty vertices or delaying an explicit rebuild.
			if ( !immediate && !_nextPaintPreview ) return;

			if ( mesh.UpdateVertexData( Model ) is { } painted )
			{
				_nextPaintPreview = 1f / 60f;
				_paintedModel = painted;
				if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Subdivision ) )
					_editorEdges?.MarkDirty();
				if ( _sceneObject.IsValid() )
					_sceneObject.Model = painted;
			}
		}
	}

	protected override void OnTagsChanged()
	{
		base.OnTagsChanged();

		UpdateSceneObjectTags();
	}

	internal override void TransformChanged( GameTransform root )
	{
		if ( _sceneObject.IsValid() )
		{
			_sceneObject.Transform = Transform.InterpolatedWorld;
			if ( _preview is not null )
			{
				foreach ( var part in _preview )
					if ( part is not null ) part.Transform = _sceneObject.Transform;
			}
		}
		if ( Scene.IsEditor )
		{
			UpdateEditorRenderState();
			EditorRenderDataChanged?.Invoke();
		}

		if ( Mesh is not null && Scene.IsEditor )
		{
			// Compute face texture parameters on transform change but don't rebuild mesh now.
			var wasDirty = Mesh.IsDirty;
			Mesh.Transform = WorldTransform;
			if ( !wasDirty )
				Mesh.IsDirty = false;
		}

		if ( LightmapOffset is not null )
			UpdateLightmap();

		base.TransformChanged( root );
	}

	internal override void ApplyShapeSurfaces()
	{
		if ( Shapes.Count == 0 ) return;

		// Shapes follow model order. Creation stops at the first rejected part to preserve this mapping.
		var index = 0;
		foreach ( var body in Model.Physics.Parts )
		{
			foreach ( var part in body.Parts )
			{
				if ( index == Shapes.Count ) return;
				var shape = Shapes[index++];
				shape.Surface = Surface ?? part.Surface;
				if ( part is PhysicsGroupDescription.BodyPart.MeshPart mesh && shape._shape is PhysicsShape3d physics )
					physics.SetSurfaces( mesh.Surfaces, Surface );
			}
		}
	}

	protected override IEnumerable<PhysicsShape> CreatePhysicsShapes( PhysicsBody targetBody, Transform local )
	{
		if ( Collision == CollisionType.None )
			yield break;

		if ( Model is null || Model.Physics is null )
			yield break;

		foreach ( var part in Model.Physics.Parts )
		{
			Assert.NotNull( part, "Physics part was null" );

			var bx = local.ToWorld( part.Transform );

			if ( Collision == CollisionType.Mesh )
			{
				foreach ( var mesh in part.Meshes )
				{
					PhysicsShape shape;
					using ( targetBody._body.UseShapeSurface( mesh.Surface, mesh.Surfaces ) )
					{
						shape = targetBody.AddShape( mesh, bx, false, true );
					}
					if ( shape is null ) yield break;
					yield return shape;
				}
			}
			else if ( Collision == CollisionType.Sphere )
			{
				foreach ( var sphere in part.Spheres )
				{
					PhysicsShape shape;
					using ( targetBody._body.UseShapeSurface( sphere.Surface ) )
						shape = targetBody.AddSphereShape( bx.PointToWorld( sphere.Sphere.Center ), sphere.Sphere.Radius * MathF.Abs( bx.UniformScale ) );
					if ( shape is null ) yield break;
					yield return shape;
				}
			}
			else if ( Collision == CollisionType.Capsule )
			{
				foreach ( var capsule in part.Capsules )
				{
					PhysicsShape shape;
					using ( targetBody._body.UseShapeSurface( capsule.Surface ) )
						shape = targetBody.AddCapsuleShape( bx.PointToWorld( capsule.Capsule.CenterA ), bx.PointToWorld( capsule.Capsule.CenterB ), capsule.Capsule.Radius * MathF.Abs( bx.UniformScale ) );
					if ( shape is null ) yield break;
					yield return shape;
				}
			}
			else if ( Collision == CollisionType.Hull )
			{
				foreach ( var hull in part.Hulls )
				{
					PhysicsShape shape;
					using ( targetBody._body.UseShapeSurface( hull.Surface ) )
					{
						shape = targetBody.AddShape( hull, bx );
					}
					if ( shape is null ) yield break;
					yield return shape;
				}
			}
		}
	}

	void RebuildRenderMesh()
	{
		if ( !Active ) return;

		if ( Mesh is not null )
		{
			Mesh.Transform = WorldTransform;
			Mesh.SetSmoothingAngle( SmoothingAngle );

			// An edit moves the lightmap's charts
			if ( _builtMesh == Mesh && Mesh.IsDirty )
				LightmapOffset = null;

			UpdateLightmap();
		}

		var model = Model;
		var fromPreview = Mesh is { HasPreviewBuffers: true, NeedsRenderUpdate: false };
		if ( fromPreview )
			model = Mesh.CreateModel( Collision );
		else if ( _builtMesh != Mesh || Mesh?.IsDirty == true || Mesh?.IsLightmapDirty == true || !model.IsValid() )
			model = Mesh?.Rebuild( Collision );
		else
		{
			if ( Mesh?.IsVertexDataDirty == true )
				_paintedModel = Mesh.UpdateVertexData( Model ) ?? _paintedModel;
			if ( _builtCollision != Collision )
				model = Mesh?.CreateModel( Collision );
		}

		_builtMesh = Mesh;
		SetModel( model );
		if ( Scene.IsEditor && CanPreview && Mesh is not null )
		{
			// A mesh created in preview mode has no committed surface to pick yet.
			var preview = EditorRenderFlags.HasFlag( MeshRenderFlags.Preview );
			_sceneObject.RenderingEnabled = !preview;
			Mesh.HasPreviewBuffers = preview;
			if ( preview )
				ShowPreview( Mesh );
			else if ( fromPreview && _preview is null )
				ShowPreview( Mesh, committed: true );
		}
	}

	void SetModel( Model model )
	{
		_builtCollision = Collision;

		if ( !model.IsValid() )
			model = null;

		if ( Model != model )
		{
			Model = model;
			_paintedModel = null;
			RebuildImmediately();
		}

		if ( Model is null || Model.MeshCount == 0 )
		{
			DeleteSceneObject();
			return;
		}

		if ( Hidden ) return;

		if ( !_sceneObject.IsValid() )
		{
			_sceneObject = new SceneObject( Scene.SceneWorld, RenderModel, WorldTransform );
		}
		else
		{
			// The renderer can keep drawing the previous model while it loads this one.
			if ( _preview is not null && _sceneObject.Model != RenderModel )
				_previousGeometry = RenderGeometry;

			_sceneObject.Model = RenderModel;
			_sceneObject.Transform = WorldTransform;

			// We manually set the model, sceneobject needs to update based on any new materials in it
			_sceneObject.UpdateFlagsBasedOnMaterial();
		}

		_previewActive = false;
		UpdateSceneObject();
	}

	void UpdateSceneObject()
	{
		if ( !_sceneObject.IsValid() ) return;

		if ( Scene.IsEditor )
		{
			UpdateEditorRenderData();
		}

		_sceneObject.Component = this;
		UpdateSceneObjectTags();
		_sceneObject.ColorTint = Color;
		if ( RenderOrder != 0 ) _sceneObject.Attributes.Set( "RenderOrder", RenderOrder );
		UpdateRenderFlags();
		UpdateLightmap();
	}

	void UpdateRenderFlags()
	{
		// RenderingEnabled also controls mesh picking. Keep the committed model traceable.
		Apply( _sceneObject, _preview is not null );
		if ( _preview is not null )
		{
			foreach ( var part in _preview )
				if ( part is not null ) Apply( part, false );
		}

		void Apply( SceneObject obj, bool hidden )
		{
			obj.Flags.CastShadows = !hidden && RenderType != ShadowRenderType.Off;
			obj.Flags.CastShadowsTwoSided = RenderType == ShadowRenderType.TwoSided;
			obj.Flags.ExcludeGameLayer = hidden || RenderType == ShadowRenderType.ShadowsOnly;
		}
	}

	/// <summary>
	/// Hide In Game meshes still render in the editor, tag them so editor bakes (envmaps, indirect light volumes) can leave them out.
	/// </summary>
	void UpdateSceneObjectTags()
	{
		if ( !_sceneObject.IsValid() ) return;

		_sceneObject.Tags.SetFrom( GameObject.Tags );

		if ( HideInGame )
			_sceneObject.Tags.Add( HideInGameTag );

		if ( Scene.IsEditor )
		{
			_sceneObject.Tags.Add( "editor_mesh" );
			if ( _preview is not null )
			{
				foreach ( var part in _preview )
					part?.Tags.SetFrom( _sceneObject.Tags );
			}
			UpdateEditorRenderState();
		}
	}
}
