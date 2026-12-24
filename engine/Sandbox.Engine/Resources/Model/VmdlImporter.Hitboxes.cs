using Borealis.Source2.Models;
using System.Collections;
using System.IO;

namespace Sandbox;

internal static partial class VmdlImporter
{
	static List<(string Set, int Index, int Shape, bool TranslationOnly)> AddHitboxes( ModelBuilder builder, List<Dictionary<string, object>> sets, Func<uint, Surface> resolveSurface )
	{
		var properties = new List<(string, int, int, bool)>();
		var builders = new Dictionary<string, HitboxSetBuilder>( StringComparer.OrdinalIgnoreCase );
		var structural = StructuralComparisons.StructuralEqualityComparer;
		var seen = new HashSet<object[]>( EqualityComparer<object[]>.Create( structural.Equals, structural.GetHashCode ) );
		foreach ( var entry in sets )
		{
			var data = entry.GetValueOrDefault( "value" ) as Dictionary<string, object> ?? entry;
			var setName = (string)data["m_name"];
			if ( !builders.TryGetValue( setName, out var set ) )
				builders.Add( setName, set = builder.AddHitboxSet( setName ) );
			foreach ( var box in Kv.Objects( data.GetValueOrDefault( "m_HitBoxes" ) ?? data.GetValueOrDefault( "m_hitboxes" ) ) )
			{
				var bone = box.GetValueOrDefault( "m_sBoneName" ) as string;
				if ( string.IsNullOrWhiteSpace( bone ) ) continue;
				var name = box.GetValueOrDefault( "m_name" ) as string;
				if ( string.IsNullOrWhiteSpace( name ) ) name = bone;
				Vector3 min = Kv.Vector3( box["m_vMinBounds"] );
				Vector3 max = Kv.Vector3( box["m_vMaxBounds"] );
				var radius = (float)Kv.Number( box.GetValueOrDefault( "m_flShapeRadius" ) );
				var shape = (int)Kv.Number( box.GetValueOrDefault( "m_nShapeType" ) );
				var surface = box.GetValueOrDefault( "m_sSurfaceProperty" ) as string;
				var group = (int)Kv.Number( box.GetValueOrDefault( "m_nGroupId" ), -1 );
				var translationOnly = box.GetValueOrDefault( "m_bTranslationOnly" ) is true;
				// The same hitboxes can be embedded in each LOD mesh.
				var tags = box.GetValueOrDefault( "m_HitboxTags" ) as object[];
				var hull = box.GetValueOrDefault( "m_HullPoints" ) as object[];
				if ( !seen.Add( [setName, name, bone, shape, min, max, radius, surface, group, translationOnly, tags, hull] ) ) continue;
				if ( shape == 3 || translationOnly ) properties.Add( (setName, set.Hitboxes.Count, shape, translationOnly) );
				var hitbox = shape switch
				{
					0 => set.AddBox( name, bone, new BBox( min, max ) ),
					1 => set.AddSphere( name, bone, new Sphere( min, radius ) ),
					2 or 3 => set.AddCapsule( name, bone, new Capsule( min, max, radius ) ),
					4 => set.AddHull( name, bone, hull.Select( p => (Vector3)Kv.Vector3( p ) ).ToArray() ),
					_ => throw new InvalidDataException( $"Unsupported hitbox shape {shape} on {name}" )
				};
				if ( !string.IsNullOrEmpty( surface ) && resolveSurface?.Invoke( new StringToken( surface ).Value ) is { } resolved )
					surface = resolved.PhysicsName;
				hitbox.WithSurface( surface );
				if ( tags is not null )
					foreach ( var tag in tags.OfType<string>() ) hitbox.AddTag( tag );
				if ( group >= 0 && hitbox.Tags.Count < 16 ) hitbox.AddTag( $"hitgroup_{group}" );
			}
		}
		return properties;
	}

	// The builder carries cylinder endpoints as a capsule and has no translation-only flag.
	static void ApplyHitboxProperties( Model model, List<(string Set, int Index, int Shape, bool TranslationOnly)> properties )
	{
		foreach ( var (set, index, shape, translationOnly) in properties )
		{
			var box = model.native.FindHitboxSetByName( set, 0 ).pHitbox( index );
			box.m_nShapeType = (byte)shape;
			box.m_bTranslationOnly = translationOnly;
		}
	}
}
