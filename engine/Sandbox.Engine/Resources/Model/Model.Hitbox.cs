namespace Sandbox;

/// <summary>
/// A set of hitboxes on a model. Hitboxes can be boxes, spheres, capsules, cylinders or convex hulls.
/// </summary>
public partial class HitboxSet
{
	readonly List<Box> _all = new();

	internal HitboxSet( ModelBones bones, CHitBoxSet set )
	{

		// empty set
		if ( !set.IsValid || set.numhitboxes() == 0 )
		{
			return;
		}

		for ( int i = 0; i < set.numhitboxes(); i++ )
		{
			var box = new Box( bones, set.pHitbox( i ) );
			_all.Add( box );
		}
	}

	/// <summary>
	/// All hitboxes in this set
	/// </summary>
	public IReadOnlyList<Box> All => _all;

	/// <summary>
	/// A single hitbox on the model. Its geometry is in bone-local space.
	/// </summary>
	public class Box
	{
		const int HITBOX_SHAPE_BOX = 0;
		const int HITBOX_SHAPE_SPHERE = 1;
		const int HITBOX_SHAPE_CAPSULE = 2;
		const int HITBOX_SHAPE_CYLINDER = 3;
		const int HITBOX_SHAPE_HULL = 4;

		internal Box( ModelBones bones, CHitBox cHitBox )
		{
			Name = cHitBox.m_name;
			TranslationOnly = cHitBox.m_bTranslationOnly;
			SurfaceName = cHitBox.m_sSurfaceProperty;

			Bone = bones.GetBone( (StringToken)cHitBox.m_sBoneName );

			Shape = cHitBox.m_nShapeType switch
			{
				HITBOX_SHAPE_HULL => new Hull( cHitBox ),
				HITBOX_SHAPE_SPHERE => new Sphere( cHitBox.m_vMinBounds, cHitBox.m_flShapeRadius ),
				HITBOX_SHAPE_CAPSULE => new Capsule( cHitBox.m_vMinBounds, cHitBox.m_vMaxBounds, cHitBox.m_flShapeRadius ),
				HITBOX_SHAPE_CYLINDER => new Cone( cHitBox.m_vMinBounds, cHitBox.m_vMaxBounds, cHitBox.m_flShapeRadius, cHitBox.m_flShapeRadius ),
				_ => new BBox( cHitBox.m_vMinBounds, cHitBox.m_vMaxBounds )
			};

			Tags = new TagSet();

			for ( int i = 0; i < 16; i++ )
			{
				var tagToken = cHitBox.GetTag( i );
				if ( string.IsNullOrEmpty( tagToken ) ) break;

				Tags.Add( tagToken );
			}
		}


		public string Name { get; init; }
		internal bool TranslationOnly { get; init; }
		public string SurfaceName { get; init; }
		public BoneCollection.Bone Bone { get; init; }
		public ITagSet Tags { get; init; }

		/// <summary>
		/// A Sphere, Capsule, Cone, BBox or <see cref="Hull"/> in bone-local space.
		/// </summary>
		public object Shape { get; init; }

		/// <summary>
		/// Get a random point inside this hitbox
		/// </summary>
		public Vector3 RandomPointInside
		{
			get
			{
				if ( Shape is Sphere sphere ) return sphere.RandomPointInside;
				if ( Shape is BBox bbox ) return bbox.RandomPointInside;
				if ( Shape is Capsule capsule ) return capsule.RandomPointInside;
				if ( Shape is Cone cone ) return cone.RandomPointInside;
				if ( Shape is Hull hull ) return hull.RandomPointInside;

				throw new NotImplementedException();
			}
		}

		/// <summary>
		/// Get a random point on the edge this hitbox
		/// </summary>
		public Vector3 RandomPointOnEdge
		{
			get
			{
				if ( Shape is Sphere sphere ) return sphere.RandomPointOnEdge;
				if ( Shape is BBox bbox ) return bbox.RandomPointOnEdge;
				if ( Shape is Capsule capsule ) return capsule.RandomPointOnEdge;
				if ( Shape is Cone cone ) return cone.RandomPointOnEdge;
				if ( Shape is Hull hull ) return hull.RandomPointOnEdge;

				throw new NotImplementedException();
			}
		}
	}

	internal void Dispose()
	{
		_all.Clear();
	}
}

public partial class Model
{
	HitboxSet _hitboxset;

	/// <summary>Gets a named hitbox set. An empty name selects the default set.</summary>
	internal HitboxSet GetHitboxSet( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return HitboxSet;
		return new HitboxSet( (ModelBones)Bones, native.FindHitboxSetByName( name, 0 ) );
	}

	/// <summary>
	/// Access to default hitbox set of this model
	/// </summary>
	public HitboxSet HitboxSet
	{
		get
		{
			if ( _hitboxset is null )
			{
				_hitboxset = new HitboxSet( (ModelBones)Bones, native.GetHitboxSetByIndex( 0, 0 ) );
			}

			return _hitboxset;
		}
	}

}
