public partial class ViewModel
{
	/// <summary>
	/// Moves and tilts the first-person model with the player's stride.
	/// </summary>
	[Property, Group( "Movement" )]
	public bool MovementBob { get; set; }

	/// <summary>
	/// Multiplies the bob while aiming down sights (on weapons with an <see cref="IronSightsWeapon"/>), eased in
	/// with the aim - below 1 keeps the sights steadier, 0 stops the bob.
	/// </summary>
	[Property, Title( "ADS Bob Scale" ), Group( "Movement" ), ShowIf( nameof( MovementBob ), true )]
	public float ADSBobScale { get; set; } = 0.15f;

	/// <summary>
	/// Scales how far the model dips on jumping and landing. 0 turns it off.
	/// </summary>
	[Property, Title( "Jump / Land Dip" ), Group( "Movement" ), ShowIf( nameof( MovementBob ), true )]
	public float JumpLandScale { get; set; } = 1f;

	/// <summary>
	/// Scales how far the muzzle tips on jumping and landing. 0 turns it off.
	/// </summary>
	[Property, Title( "Jump / Land Tilt" ), Group( "Movement" ), ShowIf( nameof( MovementBob ), true )]
	public float JumpLandTiltScale { get; set; } = 1f;

	private Vector3 _jumpLandPivot;

	/// <summary>
	/// Where the jump/land tilt turns around, relative to this object: the gun's root bone from the last pose, or the
	/// origin (the eye) on models without one.
	/// </summary>
	Vector3 GetJumpLandPivot()
	{
		if ( Renderer.IsValid() && Renderer.TryGetBoneTransform( "weapon_root", out var bone ) )
			_jumpLandPivot = WorldTransform.PointToLocal( bone.Position );

		return _jumpLandPivot;
	}

	void ApplyMovementBob( Player player, Rotation eyeRotation, ref Vector3 position, ref Rotation rotation )
	{
		var (vertical, lateral) = player.GetViewModelBob();
		var (drop, muzzleTip, grounded) = player.GetViewModelJumpLand();
		drop *= JumpLandScale;
		muzzleTip *= JumpLandTiltScale;

		// The stride bob eases out in the air, so it doesn't fight the jump and landing.
		vertical *= grounded;
		lateral *= grounded;

		if ( GetComponentInParent<IronSightsWeapon>() is { } sights )
		{
			var scale = MathX.Lerp( 1f, ADSBobScale, sights.AimBlend );
			vertical *= scale;
			lateral *= scale;
			drop *= scale;
			muzzleTip *= scale;
		}

		if ( drop != 0f || muzzleTip != 0f )
		{
			// Dropped straight down in the world and pulled back a touch.
			position += Vector3.Down * drop - eyeRotation.Forward * (drop * 0.3f);

			// The muzzle tips with its spring, rolling in slightly with it. It turns around the gun rather than the eye, so
			// it tips in the hands instead of swinging the whole model through an arc.
			var pivot = GetJumpLandPivot();
			var pivotWorld = position + rotation * pivot;
			rotation *= new Angles( muzzleTip, muzzleTip * 0.2f, -muzzleTip * 0.4f ).ToRotation();
			position = pivotWorld - rotation * pivot;
		}

		if ( vertical == 0f && lateral == 0f ) return;

		// The lift stays vertical even when the player looks up or down.
		position += (eyeRotation.Forward + Vector3.Up) * (vertical * 0.1f);
		position += eyeRotation.Right * (lateral * 0.8f);

		var tilt = new Angles( -vertical * 0.4f, -lateral * 0.3f, vertical * 0.5f );
		rotation = (rotation.Angles() + tilt).ToRotation();
	}
}
