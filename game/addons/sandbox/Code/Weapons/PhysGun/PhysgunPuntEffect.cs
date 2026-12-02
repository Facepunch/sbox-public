/// <summary>
/// The flash of a gravity punt, on the punt effect prefab. The prefab says how it looks: every <see cref="LineRenderer"/>
/// under it is a bolt and every <see cref="PointLight"/> a flash. This runs them from the muzzle to what was launched,
/// keeps them jagged and fades them out.
/// </summary>
internal sealed class PhysgunPuntEffect : Component
{
	/// <summary>
	/// How long the bolts and lights take to fade out, in seconds.
	/// </summary>
	[Property] public float Lifetime { get; set; } = 0.2f;

	/// <summary>
	/// The bolts follow what was launched, but reach no further than this from the muzzle.
	/// </summary>
	[Property] public float MaxLength { get; set; } = 320f;

	/// <summary>
	/// How far the bolts stray from a straight line, as a fraction of their length.
	/// </summary>
	[Property, Range( 0, 0.5f )] public float Jitter { get; set; } = 0.06f;

	/// <summary>
	/// How many points each bolt has, more makes it more jagged.
	/// </summary>
	[Property, Range( 2, 32 )] public int PointCount { get; set; } = 8;

	Physgun _gun;
	GameObject _target;
	Vector3 _localOffset;
	Vector3 _end;
	TimeSince _age;
	bool _started;

	// the bolts and lights with the width and colour they fade out from
	readonly List<(LineRenderer Line, Curve Width)> _bolts = new();
	readonly List<(PointLight Light, Color Color)> _lights = new();

	/// <summary>
	/// Start the flash from <paramref name="gun"/> to a point on <paramref name="target"/>. Colour the effect before this.
	/// </summary>
	public void Begin( Physgun gun, GameObject target, Vector3 localOffset )
	{
		_gun = gun;
		_target = target;
		_localOffset = localOffset;
		_end = WorldPosition;
		_age = 0;
		_started = true;

		_bolts.Clear();
		foreach ( var line in GetComponentsInChildren<LineRenderer>( true ) )
		{
			line.UseVectorPoints = true;
			line.VectorPoints = new List<Vector3>( new Vector3[PointCount] );
			_bolts.Add( (line, line.Width) );
		}

		_lights.Clear();
		foreach ( var light in GetComponentsInChildren<PointLight>( true ) )
			_lights.Add( (light, light.LightColor) );

		UpdateFlash();
	}

	protected override void OnPreRender()
	{
		if ( !_started ) return;

		if ( _age >= Lifetime )
		{
			// anything else on the prefab plays out, its TemporaryEffect cleans up
			foreach ( var (line, _) in _bolts ) line.Enabled = false;
			foreach ( var (light, _) in _lights ) light.Enabled = false;

			_started = false;
			return;
		}

		UpdateFlash();
	}

	void UpdateFlash()
	{
		// stays on the muzzle while the gun moves
		if ( _gun.IsValid() ) WorldPosition = _gun.BeamOrigin;

		var start = WorldPosition;
		var fade = 1f - _age / Lifetime;

		// keeps its last end if the object goes away
		if ( _target.IsValid() ) _end = _target.WorldTransform.PointToWorld( _localOffset );
		_end = start + (_end - start).ClampLength( MaxLength );

		var length = start.Distance( _end );
		var rotation = Rotation.LookAt( _end - start );

		foreach ( var (line, width) in _bolts )
		{
			var points = line.VectorPoints;
			for ( var i = 0; i < points.Count; i++ )
			{
				var t = i / (points.Count - 1f);

				// both ends stay put, the middle strays the most
				var stray = length * Jitter * MathF.Sin( t * MathF.PI );
				var offset = rotation.Right * Random.Shared.Float( -1f, 1f ) + rotation.Up * Random.Shared.Float( -1f, 1f );

				points[i] = Vector3.Lerp( start, _end, t ) + offset * stray;
			}

			line.Width = width with { ValueRange = width.ValueRange * fade };
		}

		foreach ( var (light, color) in _lights )
			light.LightColor = color * fade;
	}
}
