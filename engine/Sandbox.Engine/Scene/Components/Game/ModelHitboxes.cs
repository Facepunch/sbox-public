
namespace Sandbox;

/// <summary>
/// Hitboxes from a model
/// </summary>
[Expose]
[Title( "Hitboxes From Model" )]
[Category( "Game" )]
[Icon( "psychology_alt" )]
public sealed class ModelHitboxes : Component, Component.ExecuteInEditor
{
	HitboxSystem system;

	SkinnedModelRenderer _renderer;

	/// <summary>
	/// The target SkinnedModelRenderer that holds the model/skeleton you want to 
	/// take the hitboxes from.
	/// </summary>
	[Property]
	public SkinnedModelRenderer Renderer
	{
		get => _renderer;
		set
		{
			if ( _renderer == value ) return;

			Clear();

			_renderer = value;

			AddFrom( Renderer );
		}
	}

	string _hitboxSetName;

	/// <summary>The model hitbox set to use for traces. Leave empty to use the default set.</summary>
	[Property]
	public string HitboxSetName
	{
		get => _hitboxSetName;
		set
		{
			if ( _hitboxSetName == value ) return;
			_hitboxSetName = value;
			Rebuild();
		}
	}

	GameObject _target;

	/// <summary>
	/// The target GameObject to report in trace hits. If this is unset we'll defaault to the gameobject on which this component is.
	/// </summary>
	[Property]
	public GameObject Target
	{
		get => _target;
		set
		{
			if ( _target == value ) return;

			_target = value;

			Rebuild();
		}
	}

	protected override void OnAwake()
	{
		Scene.GetSystem( out system );
	}

	protected override void OnEnabled()
	{
		Rebuild();
	}

	protected override void OnDisabled()
	{
		Clear();
	}

	protected override void OnDestroy()
	{
		Clear();
	}

	public void Rebuild()
	{
		Clear();
		AddFrom( Renderer );
	}

	void Clear()
	{
		if ( Renderer.IsValid() )
		{
			Renderer.ModelChanged -= Rebuild;
		}

		foreach ( var h in Hitboxes )
		{
			h.Dispose();
		}

		Hitboxes.Clear();
	}

	private void AddFrom( SkinnedModelRenderer anim )
	{
		if ( system is null ) return;
		if ( !Active ) return;
		if ( !anim.IsValid() ) return;

		_builtScale = anim.WorldScale;

		anim.ModelChanged += Rebuild;

		if ( anim.Model is null ) return;

		foreach ( var hb in anim.Model.GetHitboxSet( HitboxSetName ).All )
		{
			if ( hb.Bone is null )
				continue;

			anim.TryGetBoneTransform( hb.Bone, out var tx );

			var body = system.PhysicsWorld.CreateBody( new PhysicsBodySettings
			{
				Position = tx.Position,
				Rotation = hb.TranslationOnly ? Rotation.Identity : tx.Rotation
			} );
			PhysicsShape shape = null;

			var hitbox = new Hitbox( Target ?? GameObject, hb.Bone, hb.Tags, body ) { TranslationOnly = hb.TranslationOnly };

			if ( hb.Shape is Sphere sphere )
			{
				shape = body.AddSphereShape( sphere.Center * tx.Scale, sphere.Radius * tx.UniformScale );
			}
			else if ( hb.Shape is Capsule capsule )
			{
				shape = body.AddCapsuleShape( capsule.CenterA * tx.Scale, capsule.CenterB * tx.Scale, capsule.Radius * tx.UniformScale );
				shape.Tags.SetFrom( GameObject.Tags );
			}
			else if ( hb.Shape is Cone cone )
			{
				shape = body.AddConeShape( cone.CenterA * tx.Scale, cone.CenterB * tx.Scale, cone.RadiusA * tx.UniformScale, cone.RadiusB * tx.UniformScale );
				shape.Tags.SetFrom( GameObject.Tags );
			}
			else if ( hb.Shape is BBox box )
			{
				box = new BBox( box.Mins * tx.Scale, box.Maxs * tx.Scale );
				shape = body.AddBoxShape( box.Center, Rotation.Identity, box.Extents );
				shape.Tags.SetFrom( GameObject.Tags );
				hitbox.Bounds = box;
			}
			else if ( hb.Shape is HitboxSet.Hull hull )
			{
				var points = new Vector3[hull.Points.Count];
				for ( int i = 0; i < points.Length; i++ )
					points[i] = hull.Points[i] * tx.Scale;

				shape = body.AddHullShape( Vector3.Zero, Rotation.Identity, points );
				hitbox.Bounds = BBox.FromPoints( points );
			}

			if ( shape is not null )
			{
				shape.SurfaceMaterial = hb.SurfaceName;
				shape.Tags.SetFrom( GameObject.Tags );
				shape.BoneIndex = hb.Bone.Index;

				body.Component = this;

				AddHitbox( hitbox );
			}
			else
			{
				hitbox?.Dispose();
				body.Remove();
			}
		}
	}

	public void UpdatePositions()
	{
		if ( !Renderer.IsValid() ) return;

		if ( NeedsRebuild )
		{
			if ( ThreadSafe.IsMainThread )
			{
				Rebuild();
				return;
			}

			// Worker traces can't rebuild bodies, so they use the old hitboxes until the main thread has
			if ( !_rebuildQueued )
			{
				_rebuildQueued = true;
				MainThread.Queue( RebuildQueued );
			}
		}

		foreach ( var hitbox in Hitboxes )
		{
			if ( Renderer.TryGetBoneTransform( hitbox.Bone, out var tx ) )
			{
				if ( hitbox.TranslationOnly ) tx.Rotation = Rotation.Identity;
				hitbox.Body._body.Transform = tx.WithScale( 1 );
			}
		}
	}

	internal readonly List<Hitbox> Hitboxes = new();

	Vector3 _builtScale = Vector3.One;

	bool _rebuildQueued;

	bool NeedsRebuild => Renderer.IsValid() && !Renderer.WorldScale.AlmostEqual( _builtScale );

	void RebuildQueued()
	{
		_rebuildQueued = false;
		if ( !IsValid || !NeedsRebuild ) return;

		// Worker traces move these bodies under the system's lock
		lock ( Scene.GetSystem<HitboxSystem>() )
		{
			Rebuild();
		}
	}

	public void AddHitbox( Hitbox hitbox )
	{
		Hitboxes.Add( hitbox );
	}

	/// <summary>
	/// The gameobject tags have changed, update collision tags on the target objects
	/// </summary>
	protected override void OnTagsChanged()
	{
		foreach ( var box in Hitboxes )
		{
			if ( box is null ) continue;

			foreach ( var shape in box.Body.Shapes )
			{
				shape.Tags.SetFrom( GameObject.Tags );
			}
		}
	}
}
