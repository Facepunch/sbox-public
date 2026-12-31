using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Reads what a document has on its bones: attachments, hitboxes, and which bones there are to begin with.</summary>
static class ModelParts
{
	const int MaxInfluences = 3;

	/// <summary>Places on the model, each on up to three bones.</summary>
	public static List<MeshAttachment> Attachments( ModelContents model )
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var attachments = new List<MeshAttachment>();
		foreach ( var node in model.Document.In( "AttachmentList", "Attachment" ) )
		{
			if ( !names.Add( node.Name ) )
			{
				model.Warning( "It's left out, as there's one with its name already", node );
				continue;
			}

			// It's relative to a bone itself, which can share it with others
			var influences = node.InFolders.Where( x => x.Is( "AttachmentBase" ) ).Prepend( node ).OrderByDescending( WeightOf ).Take( MaxInfluences ).ToArray();
			var total = influences.Length == 1 ? 1 : influences.Sum( WeightOf );
			if ( total == 0 ) (influences, total) = ([node], 1);
			if ( total < 0 ) model.Warning( "It's left out, as it weighs nothing", node );
			else attachments.Add( new( node.Name, [.. influences.Select( x => Influence( x, WeightOf( x ) / total ) )] ) { IgnoreRotation = node.Data.GetBool( "ignore_rotation" ) } );
		}
		return attachments;

		static float WeightOf( ModelNode node ) => node.Data.GetFloat( "weight", 1 );

		static MeshAttachmentInfluence Influence( ModelNode node, float weight )
		{
			var bone = node.Data.GetString( "parent_bone" );
			return new( bone, new( node.Data.GetVector3( "relative_origin" ), node.Data.GetAngles( "relative_angles" ) ), weight, bone.Length == 0 );
		}
	}

	public static List<MeshHitboxSet> HitboxSets( ModelContents model ) => [.. model.Document.In( "HitboxSetList", "HitboxSet" )
		.Select( x => new MeshHitboxSet( x.Name, [.. x.Below.Where( y => y.Is( "HitboxBase" ) ).Select( Hitbox )] ) )];

	static MeshHitbox Hitbox( ModelNode node )
	{
		var data = node.Data;
		var bone = data.GetString( "parent_bone" );
		var name = node.Name.Length > 0 ? node.Name : bone;
		var center = data.GetVector3( "center" );
		var hitbox = node.Kind switch
		{
			"Hitbox" => new MeshHitbox( name, bone, MeshHitboxShape.Box ) { Min = data.GetVector3( "hitbox_mins", new( -1 ) ), Max = data.GetVector3( "hitbox_maxs", Vector3.One ) },
			"HitboxSphere" => new( name, bone, MeshHitboxShape.Sphere ) { Min = center, Max = center },
			_ => new( name, bone, node.Is( "HitboxCylinder" ) ? MeshHitboxShape.Cylinder : MeshHitboxShape.Capsule ) { Min = data.GetVector3( "point0" ), Max = data.GetVector3( "point1", new( 2, 0, 0 ) ) },
		};
		return hitbox with
		{
			Radius = hitbox.Shape == MeshHitboxShape.Box ? 0 : data.GetFloat( "radius", 2 ),
			Surface = data.GetString( "surface_property" ),
			TranslationOnly = data.GetBool( "translation_only" ),
			Tags = data.GetString( "tags" ).Split( " \t\r\n,;/\\".ToCharArray(), StringSplitOptions.RemoveEmptyEntries ),
			Color = default,
		};
	}

	/// <summary>Which bones a document wants to do without.</summary>
	enum Culling
	{
		/// <summary>Every one that nothing's on.</summary>
		Unused,

		/// <summary>Those that nothing's on, nor on any after them.</summary>
		UnusedEnds,

		None,
	}

	static Culling CullingOf( ModelDocument document )
	{
		if ( ResourceReference.NameOf( document.Root.Data.Get( "skeleton_name" ) ).Length > 0 ) return Culling.None;
		var list = document.Singleton( "BoneMarkupList" ).Data;
		return list.GetBool( "disabled" ) ? Culling.Unused : list.GetString( "bone_cull_type" ) switch
		{
			"None" => Culling.None,
			"Leaf Only" => Culling.UnusedEnds,
			_ => Culling.Unused,
		};
	}

	/// <summary>The bones that stay in meshes though they don't move any of them.</summary>
	public static HashSet<string> KeptBones( ModelContents model )
	{
		var kept = model.Bones.All.Where( x => x.IsKept ).Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		kept.UnionWith( model.Document.In( "BoneMarkupList", "BoneMarkup" ).Where( x => x.Data.GetBool( "do_not_discard" ) ).Select( x => x.Data.GetString( "target_bone" ) ) );
		if ( CullingOf( model.Document ) != Culling.Unused ) kept.UnionWith( UsedBones( model ).All.Select( x => x.Name ) );
		return kept;
	}

	/// <summary>A copy of the skeleton without the bones the document doesn't need.</summary>
	public static ModelBones UsedBones( ModelContents model )
	{
		var bones = model.Bones.Copy();
		var culling = CullingOf( model.Document );
		if ( culling == Culling.None ) return bones;

		var used = Users( model ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var bone in bones.All.Reverse().ToArray() )
		{
			if ( bone.IsKept || used.Contains( bone.Name ) ) continue;
			if ( culling == Culling.Unused || bone.Children.Count == 0 ) bones.Remove( bone );
		}
		return bones;
	}

	/// <summary>The name of the bone everything is on, more than once when there's more on it.</summary>
	static IEnumerable<string> Users( ModelContents model )
	{
		foreach ( var mesh in model.Meshes.Values )
		{
			if ( mesh.ParentBone is not null ) yield return mesh.ParentBone;
			if ( mesh.Mesh.Skin is not { } skin ) continue;
			foreach ( var joint in skin.Influences.Where( x => x.Weight > 0 ).Select( x => x.Joint ).Distinct() ) yield return mesh.Bones[skin.Joints[joint]].Name;
		}
		foreach ( var node in model.Document.Root.Below )
		{
			if ( node.Kind == "Bone" ) continue;
			foreach ( var key in ModelModifiers.BoneKeys( node ) ) yield return node.Data.GetString( key );
			if ( node.Is( "PhysicsBodyMarkup" ) ) yield return node.Data.GetString( "target_body" );
			foreach ( var bone in ModelGameData.BonesOf( model, node ) ) yield return bone;
		}
	}
}
