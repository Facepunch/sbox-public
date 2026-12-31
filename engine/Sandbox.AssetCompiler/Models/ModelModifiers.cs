using System.Collections.Frozen;
using Sandbox.AssetCompiler.Physics;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Does what the nodes of a document's ModelModifierList say to a model: they change all of it, in order.</summary>
static class ModelModifiers
{
	public static void Apply( ModelContents model )
	{
		foreach ( var node in Of( model ) ) Apply( model, node );
	}

	public static ModelNode[] Of( ModelContents model ) => [.. model.Document.In( "ModelModifierList", "BaseModelModifier" )];

	public static void Apply( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		switch ( node.Kind )
		{
			case "ModelModifier_ScaleAndMirror":
				Resize( model, new( data.GetFloat( "scale", 1 ), data.GetBool( "mirror_x" ), data.GetBool( "mirror_y" ), data.GetBool( "mirror_z" ), data.GetBool( "flip_bone_forward" ) ) );
				if ( data.GetBool( "swap_left_and_right_bones" ) ) RenameBones( model, model.Bones.SwappedSides() );
				break;
			case "ModelModifier_Translate":
				Translate( model, data.GetVector3( "translation" ) );
				break;
			case "ModelModifier_DisableMorph":
				foreach ( var list in (string[])["MorphControlList", "MorphRuleList"] ) model.Document.Singleton( list ).Children.Clear();
				foreach ( var mesh in model.Meshes.Values ) mesh.RemoveMorphs();
				break;
			case "RenameBone":
				RenameBone( model, node );
				break;
			case "ReplaceResourceReferenceSubstring":
				// Has never replaced anything, and there are models that would look different if it did
				break;
			case "CopyMeshSkinning":
				CopySkin( model, node );
				break;
		}
	}

	/// <summary>Makes a model bigger or smaller, or turns it around.</summary>
	static void Resize( ModelContents model, ScaleAndMirror by )
	{
		var bones = model.Bones;
		foreach ( var mesh in model.Meshes.Values ) mesh.Resize( by );

		// What's on an attachment needs to know where that was
		foreach ( var node in model.Document.Root.Below.OrderBy( x => x.Is( "Attachment" ) ) ) ResizeNode( node );
		foreach ( var node in model.Document.Root.Below ) ModelGameData.Resize( model, node, by );

		model.Physics.Resize( by );
		bones.Resize( by );
		var place = model.Place;
		model.Place = place is null ? x => by.Bone( x ) : x => by.Bone( place( x ) );

		ModelBone BoneOf( ModelNode node, string key ) => bones.Find( node.Data.GetString( key ) );

		void ResizeNode( ModelNode node )
		{
			var data = node.Data;
			if ( node.Is( "AttachmentBase" ) || node.Kind is "AnimConstraintBoneInput" or "AnimConstraintSlave" )
			{
				Move( node, "relative_origin", "relative_angles", x => by.Child( x, BoneOf( node, "parent_bone" )?.World ) );
			}
			else if ( node.Kind == "AnimConstraintAttachmentInput" )
			{
				var attachment = PlaceOf( model, data.GetString( "parent_attachment" ) );
				Move( node, "relative_origin", "relative_angles", x => attachment is { } on ? Beside( on, x ) : by.Transform( x ) );
			}
			else if ( node.Is( "Bounds" ) ) ResizeBox( "mins", "maxs", null, new( -1, -1, 0 ) );
			else if ( node.Kind == "Hitbox" ) ResizeBox( "hitbox_mins", "hitbox_maxs", BoneOf( node, "parent_bone" )?.World, new( -1 ) );
			else if ( node.Kind == "HitboxSphere" )
			{
				node.Set( "center", by.Point( data.GetVector3( "center" ), BoneOf( node, "parent_bone" )?.World ) );
				node.Set( "radius", data.GetFloat( "radius", 2 ) * by.Scale );
			}
			else if ( node.Is( "HitboxCapsule" ) )
			{
				var bone = BoneOf( node, "parent_bone" )?.World;
				node.Set( "point0", by.Point( data.GetVector3( "point0" ), bone ) );
				node.Set( "point1", by.Point( data.GetVector3( "point1", new( 2, 0, 0 ) ), bone ) );
				node.Set( "radius", data.GetFloat( "radius", 2 ) * by.Scale );
			}
			else if ( node.Is( "BreakPiece" ) )
			{
				var offset = data.GetVector3( "offset" );
				node.Set( "offset", data.GetString( "placement_mode", "default" ).ToLowerInvariant() switch
				{
					"attachment" when PlaceOf( model, data.GetString( "placement_attach" ) ) is { } on => Beside( on, new( offset ) ).Position,
					"bone" => by.Point( offset, BoneOf( node, "placement_bone" )?.World ),
					_ => by.Point( offset, null ),
				} );
			}
			else if ( node.Kind == "IKRuleGround" )
			{
				foreach ( var key in (string[])["trace_height", "trace_radius"] )
				{
					if ( data.Has( key ) ) node.Set( key, data.GetFloat( key ) * by.Scale );
				}
			}

			void ResizeBox( string min, string max, Transform? bone, Vector3 fallback )
			{
				var (one, other) = (by.Point( data.GetVector3( min, fallback ), bone ), by.Point( data.GetVector3( max, Vector3.One ), bone ));
				node.Set( min, Vector3.Min( one, other ) );
				node.Set( max, Vector3.Max( one, other ) );
			}
		}

		// A bone may point the other way, but nothing else does
		Transform Beside( in Transform parent, in Transform child ) => by.Transform( parent ).ToLocal( by.Transform( parent.ToWorld( child ) ) );
	}

	/// <summary>Where an attachment is in the model, by its name.</summary>
	static Transform? PlaceOf( ModelContents model, string attachment )
	{
		if ( model.Document.Find( ModelDocNamespace.Attachment, attachment ) is not { Kind: "Attachment" } node ) return null;
		return (model.Bones.Find( node.Data.GetString( "parent_bone" ) )?.World ?? Transform.Zero).ToWorld( LocalOf( node, "relative_origin", "relative_angles" ) );
	}

	static Transform LocalOf( ModelNode node, string origin, string angles ) => new( node.Data.GetVector3( origin ), node.Data.GetAngles( angles ) );

	static void Move( ModelNode node, string origin, string angles, Func<Transform, Transform> by )
	{
		var moved = by( LocalOf( node, origin, angles ) );
		node.Set( origin, moved.Position );
		node.Set( angles, moved.Rotation.Angles() );
	}

	/// <summary>Moves a model. What's on a bone goes with that, so only the rest and the root bones need to.</summary>
	static void Translate( ModelContents model, Vector3 by )
	{
		bool IsOnBone( ModelNode node, string key ) => model.Bones.Find( node.Data.GetString( key ) ) is not null;

		foreach ( var mesh in model.Meshes.Values ) mesh.Translate( by );
		foreach ( var node in model.Document.Root.Below )
		{
			if ( node.Is( "AttachmentBase" ) && !IsOnBone( node, "parent_bone" ) ) Add( "relative_origin" );
			else if ( node.Is( "Bounds" ) ) { Add( "mins", new( -1, -1, 0 ) ); Add( "maxs", Vector3.One ); }
			else if ( node.Kind == "Hitbox" && !IsOnBone( node, "parent_bone" ) ) { Add( "hitbox_mins", new( -1 ) ); Add( "hitbox_maxs", Vector3.One ); }
			else if ( node.Kind == "HitboxSphere" && !IsOnBone( node, "parent_bone" ) ) Add( "center" );
			else if ( node.Is( "HitboxCapsule" ) && !IsOnBone( node, "parent_bone" ) ) { Add( "point0" ); Add( "point1", new( 2, 0, 0 ) ); }
			else if ( node.Kind == "BreakPieceExternal" && node.Data.GetString( "placement_mode", "default" ).ToLowerInvariant() switch
			{
				"attachment" => PlaceOf( model, node.Data.GetString( "placement_attach" ) ) is null,
				"bone" => !IsOnBone( node, "placement_bone" ),
				_ => true,
			} ) Add( "offset" );

			void Add( string key, Vector3 fallback = default ) => node.Set( key, node.Data.GetVector3( key, fallback ) + by );
		}

		model.Physics.Translate( by );
		model.Bones.Translate( by );
		var place = model.Place;
		model.Place = x => (place is null ? x : place( x )).Add( by, true );
	}

	static void RenameBone( ModelContents model, ModelNode node )
	{
		var (from, to) = (node.Data.GetString( "original_bone_name" ), node.Data.GetString( "new_bone_name" ));
		if ( to.Length == 0 ) model.Error( "The new bone name is empty", node );
		else if ( from.Length == 0 ) model.Error( "The original bone name is empty", node );
		else if ( to == from ) model.Error( "Both bone names are the same", node );
		else if ( model.Bones.Find( from ) is null && model.Bones.Find( to ) is null ) model.Error( $"There's no bone called \"{from}\" or \"{to}\"", node );
		else if ( model.Bones.Find( from ) is { } bone && model.Bones.Find( to ) is { } other && other != bone ) model.Error( $"Can't call \"{from}\" \"{to}\", as there's a bone called that", node );
		else RenameBones( model, new() { [from] = to } );
	}

	/// <summary>What the bones of nodes are under, where it isn't in the schema.</summary>
	static readonly FrozenDictionary<string, string[]> boneKeys = new Dictionary<string, string[]>
	{
		["AnimAlign"] = ["bone"],
		["ExtractMotion"] = ["root_bone_name"],
		["Foot"] = ["anklebone", "toebone"],
		["IKChainJoint"] = ["bone"],
		["IKChainOld"] = ["end_effector_bone", "root_bone", "end_effector_target_bone", "reverse_footlock_bone"],
		["IKJointConstraint_Hinge"] = ["constrained_joint"],
		["IKJointConstraint_Plane"] = ["constrained_joint"],
		["LocalHierarchy"] = ["bone_name", "new_parent_bone_name"],
	}.ToFrozenDictionary();

	/// <summary>The keys of a node that have a bone's name.</summary>
	public static IEnumerable<string> BoneKeys( ModelNode node )
	{
		if ( boneKeys.TryGetValue( node.Kind, out var keys ) ) return keys;
		if ( !ModelDocSchemaData.Instance.TryGetBySerializedName( node.Kind, out var schema ) ) return [];
		return ModelDocSchemaData.Instance.GetInheritedAttributes( schema.ClassName ).Where( x => x.SubTypeToken == "MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME" ).Select( x => x.SerializedName );
	}

	/// <param name="names">What the bones that get another name are called now, and what they will be.</param>
	static void RenameBones( ModelContents model, Dictionary<string, string> names )
	{
		if ( names.Count == 0 ) return;
		var lookup = new Dictionary<string, string>( names, StringComparer.OrdinalIgnoreCase );
		string NewName( string name ) => name is null ? null : lookup.GetValueOrDefault( name, name );

		model.Bones.Rename( lookup );
		model.Physics.RenameBones( NewName );
		foreach ( var mesh in model.Meshes.Values ) mesh.RenameBones( NewName );
		foreach ( var node in model.Document.Root.Below )
		{
			foreach ( var key in BoneKeys( node ) )
			{
				if ( node.Data.Has( key ) ) node.Set( key, NewName( node.Data.GetString( key ) ) );
			}
			ModelGameData.ChangeBones( model, node, NewName );
			if ( node.Kind != "WeightList" ) continue;
			foreach ( var weight in node.Data.GetArray( "weights" ).OfType<Kv3ObjectValue>() )
			{
				var index = weight.Members.FindLastIndex( x => x.Name == "bone" );
				if ( index >= 0 ) weight.Members[index] = new( "bone", NewName( weight.GetString( "bone" ) ) );
			}
		}

		// Files still have the names they came with
		foreach ( var (from, to) in model.NewNames ) model.NewNames[from] = NewName( to );
		foreach ( var (from, to) in lookup ) model.NewNames.TryAdd( from, to );
	}

	static void CopySkin( ModelContents model, ModelNode node )
	{
		var from = model.Document.Find( ModelDocNamespace.RenderMesh, node.Data.GetString( "source_mesh" ) );
		var to = model.Document.Find( ModelDocNamespace.RenderMesh, node.Data.GetString( "dest_mesh" ) );
		if ( from is null || !model.Meshes.TryGetValue( from, out var source ) ) model.Error( $"There's no mesh \"{node.Data.GetString( "source_mesh" )}\" to copy from", node );
		else if ( to is null || !model.Meshes.TryGetValue( to, out var target ) ) model.Error( $"There's no mesh \"{node.Data.GetString( "dest_mesh" )}\" to copy to", node );
		else if ( from == to ) model.Error( "It copies a mesh to itself", node );
		else target.CopySkin( source );
	}
}
