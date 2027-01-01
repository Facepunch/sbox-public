namespace Sandbox;

public sealed partial class WaterBody
{
	/// <summary>
	/// How strongly caustics modulate light at the material's neutral intensity of one.
	/// </summary>
	const float CausticsStrength = 0.78f;

	/// <summary>
	/// Texture brightness at the material's neutral multiplier of one.
	/// </summary>
	const float CausticsBrightness = 5f;

	readonly List<LightModulator> _caustics = [];
	readonly List<Transform?> _causticsSourceTransforms = [];
	readonly List<(Vector2 Min, Vector2 Max)> _causticsRects = [];
	readonly List<(Vector2 Min, Vector2 Max)> _causticsScratch = [];
	readonly List<(Vector2 Min, Vector2 Max)> _causticsCutouts = [];

	/// <summary>
	/// Project the material's caustics (its Caustics feature, texture, intensity, brightness, contrast and scale) onto
	/// surfaces below the lowest wave height, with one generated modulator aligned with the water's physical
	/// footprint (or non-overlapping rectangles around any <see cref="WaterCutout"/> piercing the caustics plane).
	/// Zero intensity removes them. The caustics scale multiplies the detail scale; speed and wobble
	/// follow the material's detail normals. The two-layer animation recipe is fixed.
	/// The shader animates the texture using the detail clock at ten times its rate.
	/// </summary>
	void UpdateCaustics()
	{
		var material = ActiveMaterial;
		var texture = material.GetFeature( "F_CAUSTICS" ) != 0 ? material.GetTexture( "g_tCaustics" ) : null;
		float intensity = Math.Clamp( WaterFloat( material, "CausticsIntensity" ), 0, 8 );
		if ( !IsTexture2D( texture ) || !(intensity > 0) || Application.IsDedicatedServer
			|| WorldScale.x == 0 || WorldScale.y == 0 || WorldScale.z == 0 )
		{
			DestroyCaustics();
			return;
		}

		// Collect active cutouts that intersect the caustics projection plane.
		float planeZ = -CaptureDisplacement;
		_causticsCutouts.Clear();
		_cutoutQueries.Clear();
		Scene.GetAll( _cutoutQueries );
		foreach ( var cutout in _cutoutQueries )
		{
			if ( cutout.TryGetPlaneFootprint( this, planeZ, out var min, out var max ) )
				_causticsCutouts.Add( (min, max) );
		}
		_cutoutQueries.Clear();

		var rotation = WorldRotation * Rotation.FromToRotation( Vector3.Forward, Vector3.Down );
		float strength = CausticsStrength * intensity;
		float brightness = CausticsBrightness * Math.Clamp( WaterFloat( material, "CausticsBrightness" ), 0, 16 );
		float contrast = Math.Clamp( WaterFloat( material, "CausticsContrast" ), 0, 8 );
		float scale = Math.Clamp( WaterFloat( material, "CausticsScale", 1 ), 0.01f, 16 );
		var tiling = Vector2.One * (4 * 128 / (DetailScale * scale));
		float animationTime = DetailTime * 10;
		float wobble = Math.Clamp( DetailStrength, 0, 4 ) * 0.025f;

		if ( _causticsCutouts.Count == 0 )
		{
			EnsureCausticsCount( 1 );
			var origin = SurfaceOrigin - WorldRotation.Up * CaptureDisplacement;
			var size = new Vector2( MathF.Abs( Size.y * WorldScale.y ), MathF.Abs( Size.x * WorldScale.x ) );
			ConfigureCaustics( 0, origin, rotation, size, Ocean, 0.015f, texture, strength, brightness, contrast, tiling, animationTime, wobble );
			return;
		}

		// Subtract cutout footprints from the water plane so caustics do not project into dry holes.
		var half = Ocean
			? new Vector2( OceanSimulationSize * 0.5f, OceanSimulationSize * 0.5f )
			: new Vector2( MathF.Abs( Size.x * WorldScale.x ) * 0.5f, MathF.Abs( Size.y * WorldScale.y ) * 0.5f );

		_causticsRects.Clear();
		_causticsRects.Add( (-half, half) );

		foreach ( var hole in _causticsCutouts )
		{
			_causticsScratch.Clear();
			foreach ( var rect in _causticsRects )
			{
				if ( hole.Max.x <= rect.Min.x || hole.Min.x >= rect.Max.x
					|| hole.Max.y <= rect.Min.y || hole.Min.y >= rect.Max.y )
				{
					_causticsScratch.Add( rect );
					continue;
				}

				float cx0 = MathF.Max( rect.Min.x, hole.Min.x );
				float cx1 = MathF.Min( rect.Max.x, hole.Max.x );
				float cy0 = MathF.Max( rect.Min.y, hole.Min.y );
				float cy1 = MathF.Min( rect.Max.y, hole.Max.y );

				if ( cx0 - rect.Min.x > 0.1f )
					_causticsScratch.Add( (rect.Min, new Vector2( cx0, rect.Max.y )) );
				if ( rect.Max.x - cx1 > 0.1f )
					_causticsScratch.Add( (new Vector2( cx1, rect.Min.y ), rect.Max) );
				if ( cy0 - rect.Min.y > 0.1f )
					_causticsScratch.Add( (new Vector2( cx0, rect.Min.y ), new Vector2( cx1, cy0 )) );
				if ( rect.Max.y - cy1 > 0.1f )
					_causticsScratch.Add( (new Vector2( cx0, cy1 ), new Vector2( cx1, rect.Max.y )) );
			}

			_causticsRects.Clear();
			_causticsRects.AddRange( _causticsScratch );
			if ( _causticsRects.Count == 0 )
				break;
		}

		EnsureCausticsCount( _causticsRects.Count );
		for ( int i = 0; i < _causticsRects.Count; i++ )
		{
			var rect = _causticsRects[i];
			var center = (rect.Min + rect.Max) * 0.5f;
			var extent = rect.Max - rect.Min;
			var origin = FromSurface( new Vector3( center.x, center.y, planeZ ) );
			// Modulators use local Y/Z as their width/height, corresponding to water's Y/X axes.
			var size = new Vector2( extent.y, extent.x );
			ConfigureCaustics( i, origin, rotation, size, false, 0f, texture, strength, brightness, contrast, tiling, animationTime, wobble );
		}
	}

	void EnsureCausticsCount( int count )
	{
		for ( int i = _caustics.Count - 1; i >= count; i-- )
		{
			if ( _caustics[i].IsValid() )
			{
				_caustics[i].GameObject.Enabled = false;
				_caustics[i].GameObject.Destroy();
			}
			_caustics.RemoveAt( i );
			_causticsSourceTransforms.RemoveAt( i );
		}

		while ( _caustics.Count < count )
		{
			var helper = new GameObject( GameObject, false, "Water caustics" );
			helper.Flags = GameObjectFlags.NotSaved | GameObjectFlags.Hidden | GameObjectFlags.NotNetworked;
			_caustics.Add( helper.Components.Create<LightModulator>() );
			_causticsSourceTransforms.Add( null );
		}
	}

	void ConfigureCaustics( int index, Vector3 origin, Rotation rotation, Vector2 size, bool infinite, float edgeFeather,
		Texture texture, float strength, float brightness, float contrast, Vector2 tiling, float animationTime, float wobble )
	{
		var modulator = _caustics[index];
		if ( !modulator.IsValid() )
		{
			var helper = new GameObject( GameObject, false, "Water caustics" );
			helper.Flags = GameObjectFlags.NotSaved | GameObjectFlags.Hidden | GameObjectFlags.NotNetworked;
			modulator = helper.Components.Create<LightModulator>();
			_caustics[index] = modulator;
			_causticsSourceTransforms[index] = null;
		}

		var source = new Transform( origin, rotation, 1 );
		if ( _causticsSourceTransforms[index] != source )
		{
			modulator.GameObject.WorldTransform = source;
			_causticsSourceTransforms[index] = source;
		}

		modulator.Size = size;
		modulator.Infinite = infinite;
		modulator.TwoSided = true;
		modulator.WorldSizedUVs = true;
		modulator.EdgeFeather = edgeFeather;
		modulator.Effect = LightModulator.ModulationEffect.Caustics;
		modulator.Texture = texture;
		modulator.Strength = strength;
		modulator.BlendMode = LightModulator.ModulationBlendMode.Multiply;
		modulator.Brightness = brightness;
		modulator.Contrast = contrast;
		modulator.Tiling = tiling;
		modulator.AnimationTime = animationTime;
		modulator.CausticsWobble = wobble;
		modulator.CausticsLayerScale = 1.13f;
		modulator.DistanceFeather = 10;
		modulator.GameObject.Enabled = true;
	}

	/// <summary>
	/// Remove the owned modulators when the water or its caustics are disabled.
	/// </summary>
	void DestroyCaustics()
	{
		EnsureCausticsCount( 0 );
		_causticsRects.Clear();
		_causticsScratch.Clear();
		_causticsCutouts.Clear();
	}
}
