using System;
using System.Threading;

namespace Editor.TerrainEditor;

/// <summary>Kinds of ground <see cref="TerrainGenerator"/> makes.</summary>
public enum TerrainPreset
{
	Hills,
	Mountains,
	Island,
	Canyons,
	Dunes,
}

/// <summary>
/// The height of generated ground at any position, and what covers it. Once <see cref="Wear"/> has worked out where its rivers run it only
/// depends on the position, so any part of it can be made on its own and meets what's beside it.
/// </summary>
internal sealed class TerrainShape
{
	/// <summary>What covers ground, each over the ones before it.</summary>
	public enum Cover
	{
		Ground,
		/// <summary>Where water runs off: high up, on ridges and in patches.</summary>
		Dry,
		Low,
		/// <summary>What falls off steep ground and gathers under it.</summary>
		Loose,
		Steep,
		High,
	}

	public const int Covers = 6;

	const float UnitsPerMeter = 39.3701f;

	readonly TerrainPreset _preset;
	readonly uint _seed;
	readonly float _perUnit, _extent, _perMeter;
	TerrainErosion _worn;
	float _tall;

	/// <summary>The most its lowest ground is below its highest, in units.</summary>
	public float Relief { get; }

	/// <param name="preset">What it's like.</param>
	/// <param name="seed">Each has other ground.</param>
	/// <param name="extent">How far the terrain is across, in units. Bigger ones have bigger features, and an island fills it.</param>
	/// <param name="scale">How big the features are, 1 being the usual size.</param>
	public TerrainShape( TerrainPreset preset, int seed, float extent, float scale )
	{
		_preset = preset;
		_seed = Mix( (uint)seed * 0x9E3779B1u + 0x7F4A7C15u );

		// How far apart its features are on a terrain 2 km across, and how much of that their height is
		var (meters, tall) = preset switch
		{
			TerrainPreset.Hills => (900f, 0.2f),
			TerrainPreset.Mountains => (1500f, 0.22f),
			TerrainPreset.Island => (1000f, 0.2f),
			TerrainPreset.Canyons => (1000f, 0.18f),
			TerrainPreset.Dunes => (220f, 0.2f),
			_ => throw new ArgumentOutOfRangeException( nameof( preset ) ),
		};

		var across = extent / (2000 * UnitsPerMeter);
		var feature = meters * UnitsPerMeter * (preset == TerrainPreset.Island ? across : MathF.Sqrt( across ) * scale);
		_perUnit = 1 / feature;
		_perMeter = UnitsPerMeter / feature;
		_extent = extent / feature;
		Relief = feature * tall;
		_tall = 1 / tall;
	}

	/// <summary>Work out where its rivers run and what they leave. It has to be done before anything else.</summary>
	/// <param name="most">The most cells a side to do it in: more has smaller valleys, in the same places.</param>
	/// <param name="progress">Called with how much is done, up to 1.</param>
	/// <param name="cancel">Stops it with an exception.</param>
	public void Wear( int most, Action<float> progress = null, CancellationToken cancel = default )
	{
		if ( _preset == TerrainPreset.Dunes ) return;

		// Hills are too old to have small valleys
		if ( _preset == TerrainPreset.Hills ) most = Math.Min( most, 256 );

		// Rivers get to the terrain's edges from beyond them. An island's end at its coast
		_worn = new( _extent * (_preset == TerrainPreset.Island ? 1 : 1.2f), most, Start, Rock, progress, cancel );

		// Seeds that wear down more or less than most are brought nearer to the rest
		_tall *= MathF.Min( Math.Clamp( 1 / (_worn.Highest * _tall), 0.8f, 1.25f ), 1 / (_worn.Highest * _tall) );
	}

	float Start( float x, float y ) => _preset switch
	{
		TerrainPreset.Canyons => River( x, y ) < 0.012f ? 0 : 0.16f + Fbm( x, y, 3, 5 ) * 0.02f - 0.03f * (1 - Smooth( 0, 0.2f, River( x, y ) )),
		TerrainPreset.Island => 0,
		_ => 0.02f + Fbm( x * 3, y * 3, 4, 5 ) * 0.01f,
	};

	// How far a place is from a canyon's river, which runs where some noise is zero
	float River( float x, float y ) => MathF.Abs( Fbm( x * 0.7f, y * 0.7f, 2, 0 ) );

	TerrainErosion.Rock Rock( float x, float y )
	{
		var hard = 1 + 0.5f * Fbm( x * 2, y * 2, 3, 60 );
		switch ( _preset )
		{
			case TerrainPreset.Hills:
				{
					// Mostly soil, with rock standing out of it here and there
					var rolling = Smooth( -0.4f, 0.4f, Fbm( x * 0.8f, y * 0.8f, 3, 30 ) );
					var stands = Smooth( 0.1f, 0.45f, Fbm( x * 3, y * 3, 3, 70 ) );
					return new( 0.03f * (0.12f + rolling), hard, 0.4f + 0.7f * stands, 6e-4f * (1 - 0.85f * stands) );
				}

			case TerrainPreset.Island:
				{
					// It doesn't reach the edges, and the sea bed's flat there, so more regions can go beside it
					var away = MathF.Sqrt( x * x + y * y ) + Fbm( x * 1.4f, y * 1.4f, 4, 20 ) * 0.42f;
					var land = 1 - Smooth( 0.35f, 0.95f, away );
					land *= 1 - Smooth( 0.7f, 0.95f, MathF.Max( MathF.Abs( x ), MathF.Abs( y ) ) );
					if ( land < 0.02f ) return new( -1, 1, 1, 0 );

					var peaks = Smooth( -0.3f, 0.5f, Fbm( x * 1.6f, y * 1.6f, 3, 30 ) );
					var stands = Smooth( -0.3f, 0.4f, Fbm( x * 3.5f, y * 3.5f, 3, 70 ) );
					return new( 0.06f * land * land * (0.25f + peaks), hard, 0.38f + 0.8f * stands * Smooth( 0.05f, 0.3f, land ), 3e-5f );
				}

			case TerrainPreset.Canyons:
				// Layers of rock that wear away at different rates
				return River( x, y ) < 0.012f ? new( -1, 1, 1, 0 ) : new( 0, 0.0065f * hard, 3 + Fbm( x * 4, y * 4, 2, 70 ), 0, 16, 0.5f, Noise( x * 0.8f, y * 0.8f, 40 ) * 0.8f );

			default:
				{
					// Ranges, with wide valleys between them. Some of the rock stands as cliffs and some only as slopes
					var range = Smooth( -0.35f, 0.45f, Fbm( x * 0.7f, y * 0.7f, 3, 30 ) );
					var stands = Smooth( -0.3f, 0.4f, Fbm( x * 2.5f, y * 2.5f, 3, 70 ) + (range - 0.5f) * 0.35f );
					return new( 0.05f * (0.03f + range), hard, 0.43f + 0.76f * stands, 3e-5f );
				}
		}
	}

	// Bends the rivers, which would run too straight
	(float X, float Y) Bent( float x, float y )
	{
		var amount = _preset == TerrainPreset.Island ? 0.02f : 0.04f;
		return (x + Fbm( x * 3, y * 3, 3, 81 ) * amount, y + Fbm( x * 3, y * 3, 3, 91 ) * amount);
	}

	/// <summary>The height at a position from the middle of the terrain, from 0 at the lowest ground to 1 at the highest.</summary>
	public float Height( float x, float y )
	{
		x *= _perUnit;
		y *= _perUnit;
		if ( _preset == TerrainPreset.Dunes ) return Math.Clamp( Dunes( x, y ), 0, 1 );

		var (atX, atY) = Bent( x, y );
		var ground = _worn.At( atX, atY );
		var height = ground.x;

		// Beaches and the floors of canyons are flat
		var flat = _preset switch { TerrainPreset.Island => 0.006f, TerrainPreset.Canyons => 0.008f, _ => 0 };
		if ( flat > 0 ) height = height * height / (height + flat);

		// Rock's rough and soil isn't
		var rock = Smooth( 0.5f, 1, ground.y );
		var crags = 0f;
		if ( rock > 0 )
		{
			float amplitude = 1, frequency = _preset == TerrainPreset.Canyons ? 1 / 25f : 1 / 40f;
			for ( uint i = 0; i < 4; i++, amplitude *= 0.5f, frequency *= 2.1f )
				crags += (0.3f - MathF.Abs( Noise( x / _perMeter * frequency, y / _perMeter * frequency, 200 + i ) )) * amplitude;
		}

		var rough = rock * crags * 5 + 0.6f * Fbm( x / _perMeter / 25, y / _perMeter / 25, 3, 220 ) * Smooth( 0, 0.02f, ground.x );
		return Math.Clamp( (height + rough * _perMeter) * _tall, 0, 1 );
	}

	/// <summary>How much of each <see cref="Cover"/> there is over the ones before it at a position.</summary>
	/// <param name="x">Where it is.</param>
	/// <param name="y"></param>
	/// <param name="height">Its height.</param>
	/// <param name="slope">How steep the ground is there.</param>
	/// <param name="covers">The amounts, from 0 to 1.</param>
	public void CoverAt( float x, float y, float height, float slope, Span<float> covers )
	{
		covers.Clear();
		covers[(int)Cover.Ground] = 1;
		float patchX = x / UnitsPerMeter, patchY = y / UnitsPerMeter;
		var small = Fbm( patchX / 60, patchY / 60, 4, 300 );
		var big = Fbm( patchX / 250, patchY / 250, 3, 310 );
		x *= _perUnit;
		y *= _perUnit;
		if ( _preset == TerrainPreset.Dunes ) return;

		var (atX, atY) = Bent( x, y );
		var ground = _worn.At( atX, atY );
		var hollow = ground.z;
		var steep = slope * 0.6f + ground.y * 0.4f;

		covers[(int)Cover.Dry] = Smooth( 0.1f, 0.75f, height * (_preset == TerrainPreset.Hills ? 0.4f : 1.1f) + big * 0.75f + small * 0.4f - hollow * 0.9f + ground.y * 0.2f - 0.12f );
		covers[(int)Cover.Loose] = Smooth( 0.55f, 0.8f, ground.y + hollow * 0.8f + small * 0.35f );
		covers[(int)Cover.Steep] = Smooth( 0.62f, 0.92f, steep - hollow * 0.8f + small * 0.25f );
		switch ( _preset )
		{
			case TerrainPreset.Mountains:
				// Snow lies on all but the steepest of what's high, and further down in hollows
				var over = height - 0.5f + small * 0.12f + hollow * 0.25f;
				covers[(int)Cover.High] = Smooth( -0.05f, 0.06f, over ) * (1 - Smooth( 0.75f, 1.15f, slope * 0.7f + ground.y * 0.3f + small * 0.35f - over * 0.6f ));
				break;
			case TerrainPreset.Island:
				covers[(int)Cover.Low] = 1 - Smooth( 0.012f, 0.03f, height + small * 0.012f );
				break;
			case TerrainPreset.Canyons:
				covers[(int)Cover.Low] = 1 - Smooth( 0.04f, 0.1f, height + small * 0.04f );
				break;
		}
	}

	float Dunes( float x, float y )
	{
		// The wind blows along x. Sand climbs a dune slowly and slides down the far side as steeply as it can lie
		var along = x + Fbm( x * 0.35f, y * 0.35f, 3, 0 ) * 1.7f;
		var dune = along - MathF.Floor( along );
		const float crest = 0.72f;
		var height = dune < crest ? MathF.Pow( dune / crest, 1.6f ) : MathF.Pow( (1 - dune) / (1 - crest), 1.25f );
		var tall = Smooth( -0.45f, 0.35f, Fbm( x * 0.45f, y * 0.45f, 2, 20 ) );
		return 0.08f + height * (0.12f + 0.75f * tall) + Fbm( x * 0.8f, y * 0.8f, 2, 30 ) * 0.07f;
	}

	/// <summary>Layers of noise, each with twice the detail of the one before and turned from it, so their grids don't line up.</summary>
	float Fbm( float x, float y, int octaves, uint seed )
	{
		float sum = 0, amplitude = 1;
		for ( int i = 0; i < octaves; i++, amplitude *= 0.5f )
		{
			(x, y) = (x * 0.8f - y * 0.6f, x * 0.6f + y * 0.8f);
			sum += Noise( x, y, seed + (uint)i ) * amplitude;
			(x, y) = (x * 2, y * 2);
		}

		return sum;
	}

	/// <summary>Gradient noise from about -0.7 to 0.7.</summary>
	float Noise( float x, float y, uint seed )
	{
		int cellX = (int)MathF.Floor( x ), cellY = (int)MathF.Floor( y );
		x -= cellX;
		y -= cellY;

		var (ax, ay) = Directions[Hash( cellX, cellY, seed ) >> 24];
		var (bx, by) = Directions[Hash( cellX + 1, cellY, seed ) >> 24];
		var (cx, cy) = Directions[Hash( cellX, cellY + 1, seed ) >> 24];
		var (dx, dy) = Directions[Hash( cellX + 1, cellY + 1, seed ) >> 24];
		float a = ax * x + ay * y, b = bx * (x - 1) + by * y, c = cx * x + cy * (y - 1), d = dx * (x - 1) + dy * (y - 1);

		float u = x * x * x * (x * (x * 6 - 15) + 10), v = y * y * y * (y * (y * 6 - 15) + 10);
		return a + u * (b - a) + v * (c - a) + u * v * (a - b - c + d);
	}

	static readonly (float X, float Y)[] Directions = MakeDirections();

	static (float, float)[] MakeDirections()
	{
		var directions = new (float, float)[256];
		for ( int i = 0; i < directions.Length; i++ ) directions[i] = (MathF.Cos( i * MathF.Tau / 256 ), MathF.Sin( i * MathF.Tau / 256 ));
		return directions;
	}

	uint Hash( int x, int y, uint seed ) => Mix( (uint)x * 0x8DA6B343u ^ (uint)y * 0xD8163841u ^ (_seed + seed * 0xCB1AB31Fu) );

	internal static uint Mix( uint hash )
	{
		hash = (hash ^ hash >> 15) * 0x2C1B3C6Du;
		hash = (hash ^ hash >> 12) * 0x297A2D39u;
		return hash ^ hash >> 15;
	}

	internal static float Smooth( float from, float to, float value )
	{
		value = Math.Clamp( (value - from) / (to - from), 0, 1 );
		return value * value * (3 - 2 * value);
	}
}
