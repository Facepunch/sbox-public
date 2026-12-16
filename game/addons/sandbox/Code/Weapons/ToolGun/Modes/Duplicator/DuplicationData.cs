using System.Text.Json.Nodes;
using Sandbox.ActionGraphs;
using Sandbox.MovieMaker;

/// <summary>
/// Holds a bunch of GameObject json, a bounding box, and some preview models for a
/// duplication. This is what gets serialized to a string and stored in the Duplicator tool.
/// The objects and the bounds are created in selection space. Where the user right clicked to 
/// select is 0,0,0, and the player's view yaw is the rotation identity.
/// </summary>
public class DuplicationData
{
	/// <summary>
	/// An array of JsonObject objects, which are serialzed GameObjects
	/// </summary>
	public JsonArray Objects { get; set; }

	/// <summary>
	/// The bounds are used to work out where to place the duplication, so it
	/// doesn't clip through the floor.
	/// </summary>
	public BBox Bounds { get; set; }

	/// <summary>
	/// Describes where to draw a model for the preview. Building blocks have no model resource to
	/// save, so they store their <paramref name="Builder"/> recipe and are regenerated to draw.
	/// </summary>
	public record struct PreviewModel( Model Model, Transform Transform, Transform[] Bones, BBox Bounds, BuilderRecipe Builder = null );

	/// <summary>
	/// A list of preview models to help visualze where the duplication will be placed
	/// </summary>
	public List<PreviewModel> PreviewModels { get; set; }

	/// <summary>
	/// Packages used in this
	/// </summary>
	public List<string> Packages { get; set; }

	/// <summary>
	/// This dupe without its <see cref="Objects"/>, as JSON. It can't be pasted, but it draws the same preview,
	/// at a fraction of the size.
	/// </summary>
	public string SerializePreview() => Json.Serialize( new DuplicationData { Bounds = Bounds, PreviewModels = PreviewModels, Packages = Packages } );

	// Keep scene setup, playback, actions and player state out of contraptions.
	static readonly Type[] BlockedComponents =
	[
		typeof( MeshComponent ), typeof( HammerMesh ), typeof( Terrain ), typeof( MapInstance ), typeof( MapObjectComponent ),
		typeof( SceneInformation ), typeof( SkyBox2D ), typeof( Skybox3D ), typeof( MapSkybox3D ),
		typeof( LightProbeVolume ), typeof( IndirectLightVolume ), typeof( VolumetricFogController ),
#pragma warning disable CS0618 // Older dupes can still reference the legacy fog components.
		typeof( GradientFog ), typeof( CubemapFog ),
#pragma warning restore CS0618
		typeof( PostProcessVolume ), typeof( DefaultTonemapping ),
		typeof( ScreenPanel ), typeof( WorldInput ), typeof( AudioListener ), typeof( Voice ),
		typeof( CameraViewSystem ), typeof( DeathCameraTarget ),
		typeof( MoviePlayer ), typeof( ActionsInvoker ), typeof( IActionComponent ),
		typeof( NetworkHelper ), typeof( SpawnPoint ), typeof( PlayerController ),
		typeof( Player ), typeof( PlayerData ), typeof( PlayerInventory ), typeof( PlayerLoadout ), typeof( PlayerStats ),
		typeof( PlayerObserver ), typeof( PlayerCarry ), typeof( PlayerFlashlight ), typeof( PlayerDamageIndicators ), typeof( PlayerFallDamage )
	];

	static bool IsBlocked( Type type, HashSet<Type> checkedTypes )
	{
		// A required component can be created during deserialization without appearing in the dupe.
		// Visit each type once per paste, including cycles in addon dependencies.
		if ( !checkedTypes.Add( type ) ) return false;
		foreach ( var blocked in BlockedComponents )
			if ( type.IsAssignableTo( blocked ) ) return true;

		var description = Game.TypeLibrary.GetType( type );
		if ( description is null ) return false;

		foreach ( var property in description.Properties )
		{
			if ( property.HasAttribute<RequireComponentAttribute>() && property.PropertyType.IsAssignableTo( typeof( Component ) )
				&& IsBlocked( property.PropertyType, checkedTypes ) ) return true;
		}

		return false;
	}

	internal static Type ResolveComponent( string name )
	{
		// Match GameObject.Deserialize's fallback for renamed namespaces.
		var type = Game.TypeLibrary.GetType<Component>( name, true );
		var dot = name.LastIndexOf( '.' );
		if ( type is null && dot > 0 ) type = Game.TypeLibrary.GetType<Component>( name[(dot + 1)..], true );
		return type?.TargetType;
	}

	// The icon preview only needs validation. For a paste, remap the copy first so we can
	// check components and collect outside references in the same walk.
	internal static bool PreparePaste( JsonArray objects, Scene scene = null )
	{
		if ( objects is null ) return false;

		HashSet<Guid> own = null;
		if ( scene is not null )
		{
			var ids = SceneUtility.MakeIdGuidsUnique( new JsonObject { [nameof( Objects )] = objects } );
			own = ids.Values.ToHashSet();
		}

		var allowed = true;
		var checkedPrefabs = new HashSet<PrefabFile>();
		var checkedTypes = new HashSet<Type>();
		var outside = new List<JsonValue>();

		Json.WalkJsonTree( objects, ( key, value ) =>
		{
			if ( !allowed ) return value;

			if ( string.Equals( key, "__type", StringComparison.OrdinalIgnoreCase ) && value.TryGetValue<string>( out var name ) )
				allowed = ResolveComponent( name ) is not { } type || !IsBlocked( type, checkedTypes );

			// A patch can override a field without naming it as a JSON key.
			if ( string.Equals( key, "Property", StringComparison.OrdinalIgnoreCase ) && value.TryGetValue<string>( out var field ) &&
				(field.Equals( "__type", StringComparison.OrdinalIgnoreCase ) || field.Equals( "__Prefab", StringComparison.OrdinalIgnoreCase )) &&
				value.Parent is JsonObject patch && patch.Any( x => x.Key.Equals( "Value", StringComparison.OrdinalIgnoreCase ) ) )
				allowed = false;

			// IdValue addresses the prefab's own objects. Only clear references into the live scene.
			if ( own is not null && key != "IdValue" && value.TryGetValue<Guid>( out var id ) && id != Guid.Empty && !own.Contains( id ) &&
				(scene.Directory.FindByGuid( id )?.Scene == scene || scene.Directory.FindComponentByGuid( id )?.Scene == scene) )
				outside.Add( value );

			return value;
		}, ( _, obj ) =>
		{
			if ( allowed && obj["__Prefab"] is { } source )
				allowed = CheckPrefab( source, checkedPrefabs, checkedTypes );

			return obj;
		} );

		if ( !allowed ) return false;

		// Don't modify the collection while the walker is enumerating it.
		foreach ( var value in outside )
			value.ReplaceWith( Guid.Empty );

		return true;
	}

	internal static PrefabFile ResolvePrefab( JsonNode source )
	{
		var id = Json.FromNode<ResourceId>( source );
		if ( string.IsNullOrWhiteSpace( id.Path ) ) return null;
		id.Path = id.Path.Replace( ".object", ".prefab", StringComparison.OrdinalIgnoreCase );

		// Preserve the GUID for the resource library. Only pass the parsed reference to the resource converter.
		return id.Guid.HasValue ? Json.FromNode<PrefabFile>( Json.ToNode( id ) ) : PrefabFile.Load( id.Path );
	}

	// Inherited components only exist on the host's prefab, not in the patch.
	static bool CheckPrefab( JsonNode source, HashSet<PrefabFile> checkedPrefabs, HashSet<Type> checkedTypes )
	{
		try
		{
			var file = ResolvePrefab( source );
			if ( file?.RootObject is null ) return false;
			if ( !checkedPrefabs.Add( file ) ) return true;

			var prefab = file.GetScene();
			return prefab.IsValid() && !prefab.GetComponentsInChildren<Component>( true ).Any( c => IsBlocked( c.GetType(), checkedTypes ) );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Couldn't inspect dupe prefab: {ex.Message}" );
			return false;
		}
	}

	/// <summary>
	/// Create DuplicationData from a bunch of objects.
	/// center is the transform to use as the origin for the duplication.
	/// The rotation of center should be the player's view yaw when they made the selection.
	/// </summary>
	public static DuplicationData CreateFromObjects( IEnumerable<GameObject> objects, Transform center )
	{
		var dupe = new DuplicationData();
		dupe.Objects = new JsonArray();
		dupe.Bounds = BBox.FromPositionAndSize( 0, 0.01f );
		dupe.PreviewModels = new();

		List<BBox> worldBounds = new List<BBox>();

		foreach ( var obj in objects )
		{
			var entry = obj.Serialize();
			DrivenProp.RemoveDriveTags( obj, entry );
			worldBounds.Add( GetWorldBounds( obj ) );

			var localized = center.ToLocal( obj.WorldTransform );
			entry["Position"] = JsonValue.Create( localized.Position );
			entry["Rotation"] = JsonValue.Create( localized.Rotation );
			entry["Scale"] = JsonValue.Create( localized.Scale );

			dupe.Objects.Add( entry );

			foreach ( var renderer in obj.GetComponentsInChildren<ModelRenderer>() )
			{
				var model = renderer.Model ?? Model.Cube;

				if ( model.IsError ) continue;

				Transform[] bones = null;

				if ( renderer is SkinnedModelRenderer skinned )
				{
					bones = skinned.GetBoneTransforms( false );
				}

				var modelTx = center.ToLocal( renderer.WorldTransform );

				if ( renderer.GetComponent<BuilderProp>() is { } block && block.Renderer == renderer )
				{
					dupe.PreviewModels.Add( new DuplicationData.PreviewModel( null, modelTx, null, model.Bounds, block.Recipe ) );
					continue;
				}

				dupe.PreviewModels.Add( new DuplicationData.PreviewModel( model, modelTx, bones, model.Bounds ) );
			}
		}

		if ( worldBounds.Count > 0 )
		{
			var txi = new Transform( -center.Position, center.Rotation.Inverse );

			dupe.Bounds = BBox.FromBoxes( worldBounds.Select( x => x.Transform( txi ) ) );
		}

		var packages = Cloud.ResolvePrimaryAssetsFromJson( dupe.Objects );
		dupe.Packages = packages.Select( x => x.FullIdent ).ToList();


		return dupe;
	}

	public static BBox GetWorldBounds( GameObject go )
	{
		BBox box = BBox.FromPositionAndSize( 0, 0.01f );

		var rb = go.GetComponentsInChildren<Collider>( false, true ).ToArray();
		if ( rb.Length > 0 )
		{
			box = rb[0].GetWorldBounds();

			foreach ( var b in rb )
			{
				box = box.AddBBox( b.GetWorldBounds() );
			}
		}

		return box;
	}
}
