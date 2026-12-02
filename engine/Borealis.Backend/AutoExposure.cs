using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Builds a luminance histogram for exposure, measuring at most one available bucket per frame.
/// Readback starts three frames after a query and retries until its count is ready.
/// </summary>
public sealed class AutoExposure : IDisposable
{
	/// <summary>Camera tonemap parameters. Negative values select the system default.</summary>
	public struct Settings
	{
		/// <summary>The exposure's range (<c>m_flAutoExposureMin</c>, <c>Max</c>).</summary>
		public float Min, Max;

		/// <summary>A scale on the target exposure (<c>m_flExposureCompensationScalar</c>).</summary>
		public float Compensation;

		/// <summary>The histogram's targets, in percent (<c>m_flTonemapPercentTarget</c>, <c>PercentBrightPixels</c>, <c>MinAvgLum</c>).</summary>
		public float PercentTarget, PercentBrightPixels, MinAverageLuminance;

		/// <summary>How fast the exposure moves (<c>m_flRate</c>; 0 is at once) and the legacy downward factor (<c>m_flAccelerateExposureDown</c>).</summary>
		public float Rate, AccelerateDown;

		/// <summary>F-stops a second, up and down, before the rate (<c>m_flExposureAdaptationSpeedUp</c>, <c>Down</c>).</summary>
		public float SpeedUp, SpeedDown;

		/// <summary>Within this many f-stops of the target, it moves half the difference a second (<c>m_flTonemapEVSmoothingRange</c>).</summary>
		public float EvSmoothingRange;

		/// <summary>Use system defaults for every parameter.</summary>
		public static Settings Unset => new()
		{
			Min = -1,
			Max = -1,
			Compensation = -1,
			PercentTarget = -1,
			PercentBrightPixels = -1,
			MinAverageLuminance = -1,
			Rate = -1,
			AccelerateDown = -1,
			SpeedUp = -1,
			SpeedDown = -1,
			EvSmoothingRange = -1,
		};
	}

	/// <summary>Histogram buckets: sixteen of log luminance, or the classic algorithm's eight.</summary>
	public int Buckets { get; }

	/// <summary>Whether the histogram uses log luminance.</summary>
	public bool LogLuminance { get; }

	const float LogHistogramMin = -8.0f, LogHistogramMax = 5.0f;

	enum State { Initial, FirstQueryInFlight, QueryInFlight, QueryDone }

	struct Bucket
	{
		public State State;
		public bool Queried;
		public int FrameQueued;
		public int Pixels;
		public float Min, Max;
		public bool IgnoreNext;

		// Native occlusion queries count every sample of an MSAA target.
		public int Samples;

		// Uniform frames supply a count at the same latency as a query. -1 means no known count.
		public long Known;

		public readonly bool Valid => State is not (State.Initial or State.FirstQueryInFlight) && Pixels >= 0;
	}

	static readonly Settings Defaults = new()
	{
		Min = 0.25f,
		Max = 8.0f,
		Compensation = 1.0f,
		PercentTarget = 60.0f,
		PercentBrightPixels = 5.0f,
		MinAverageLuminance = 3.0f,
		Rate = 2.0f,
		AccelerateDown = 4.0f,
		SpeedUp = 1.0f,
		SpeedDown = 2.0f,
		EvSmoothingRange = 100.0f,
	};

	readonly Device gpu;
	OcclusionQueries queries;
	readonly Bucket[] buckets;
	readonly float[] movingAverage = new float[10];
	Settings overrides = Settings.Unset;
	Settings current;
	int queryFrame;
	int movingAverageValid;
	float targetScale = 1, currentScale = 1, shaderScale = 1;
	double lastTime;

	/// <summary>Creates a 16-bucket log luminance histogram (2^-8 to 2^5) or an eight-bucket classic histogram.</summary>
	public AutoExposure( Device gpu, bool logLuminance = true )
	{
		this.gpu = gpu;
		LogLuminance = logLuminance;
		Buckets = logLuminance ? 16 : 8;
		buckets = new Bucket[Buckets];
		queries = gpu.CreateOcclusionQueries( Buckets );
		for ( int i = 0; i < Buckets; i++ ) (buckets[i].Pixels, buckets[i].Known) = (-1, -1);
		for ( int i = 0; i < movingAverage.Length - 1; i++ ) movingAverage[i] = 1.0f;
		UpdateParameters();
		UpdateBucketRanges();
	}

	/// <summary>The exposure to draw this frame with (<c>GetCurrentTonemappingScale</c>).</summary>
	public float Scale => shaderScale;

	/// <summary>The exposure it's moving towards.</summary>
	public float Target => targetScale;

	/// <summary>A bucket's luminance range and the pixels counted in it, or -1 when it has no count yet, for reports.</summary>
	public (float Min, float Max, int Pixels) BucketAt( int index ) => (buckets[index].Min, buckets[index].Max, buckets[index].Valid ? buckets[index].Pixels : -1);

	/// <summary>Apply camera settings. Pass <see cref="Settings.Unset"/> to restore the defaults.</summary>
	public void SetSettings( in Settings settings )
	{
		overrides = settings;
		UpdateParameters();
	}

	/// <summary>
	/// Start a frame at <paramref name="time"/> seconds (<c>FrameUpdate</c>): read the counts that have come back, then move
	/// the exposure towards its target by the time since the last frame. The first call only notes the time.
	/// </summary>
	public void FrameUpdate( double time )
	{
		UpdateParameters();
		UpdateBucketRanges();
		queryFrame++;
		ReceiveQueries();
		CalculateScale( time );
	}

	/// <summary>
	/// Queries the middle 90% of the HDR viewport using the reserved bucket or -1 to select one.
	/// For MSAA, the query meters resolved red once per covered pixel and readback multiplies the result by the original sample count.
	/// </summary>
	public bool Draw( GraphicsContext context, ShaderFile shader, TextureHandle color, int x, int y, int width, int height, int samples = 1, int bucket = -1 )
	{
		if ( bucket >= 0 )
		{
			if ( bucket != reserved ) return false;
			reserved = -1;
		}
		else bucket = NextBucket();

		if ( bucket < 0 ) return false;

		var multisampled = samples > 1;
		buckets[bucket].Samples = Math.Max( samples, 1 );
		buckets[bucket].Known = -1;

		var info = gpu.InfoOf( color );
		int aw = (int)(width * 0.9f), ah = (int)(height * 0.9f);
		int ax = x + ((width - aw) >> 1), ay = y + ((height - ah) >> 1);

		// ComputeScreenSpaceVertices: the adjusted rect in the viewport's clip space, reading the same rect of the colour
		float left = ax / (float)info.Width, right = (ax + aw) / (float)info.Width, top = ay / (float)info.Height, bottom = (ay + ah) / (float)info.Height;
		float x0 = Lerp( -1, 1, x, x + width, ax ), x1 = Lerp( -1, 1, x, x + width, ax + aw );
		float y0 = Lerp( 1, -1, y, y + height, ay ), y1 = Lerp( 1, -1, y, y + height, ay + ah );
		ReadOnlySpan<QueryVertex> vertices =
		[
			new( x0, y1, left, bottom ),
			new( x1, y1, right, bottom ),
			new( x0, y0, left, top ),
			new( x1, y0, right, top ),
		];

		var attributes = drawAttributes;
		attributes.Clear();
		attributes.Set( "LuminanceMin", buckets[bucket].Min );
		attributes.Set( "LuminanceMax", buckets[bucket].Max );
		attributes.Set( "UseAlphaForAutoExposure", 0.0f );
		attributes.Set( "MeterRedAsMultisampled", multisampled ? 1.0f : 0.0f );
		attributes.SetCombo( "D_TONEMAP_LOG_LUM", LogLuminance ? 1 : 0 );
		attributes.SetCombo( "D_MSAA_COLOR_BUFFER", 0 );
		attributes.Set( "ColorBuffer", color );

		return context.DrawCounted( shader, attributes, MemoryMarshal.AsBytes( vertices ), QueryLayout, 4, PrimitiveTopology.TriangleStrip, queries, bucket );
	}

	/// <summary>
	/// Computes the query count for a uniform colour and reports it at the usual readback time.
	/// Returns false near a bucket boundary, where shader rounding can change the result. Call <see cref="Draw"/> in that case.
	/// </summary>
	public bool CountUniform( System.Numerics.Vector4 color, int width, int height, int samples = 1, int bucket = -1 )
	{
		if ( bucket >= 0 && bucket != reserved ) return true;
		var pick = bucket >= 0 ? bucket : PickBucket();
		if ( pick < 0 ) return true;
		if ( !InRange( color, samples > 1, buckets[pick].Min, buckets[pick].Max, out var inRange ) ) return false;

		if ( bucket >= 0 ) reserved = -1;
		else Queue( pick );
		ref var counted = ref buckets[pick];
		counted.Samples = Math.Max( samples, 1 );
		counted.Known = inRange ? (long)(int)(width * 0.9f) * (int)(height * 0.9f) : 0;
		return true;
	}

	/// <summary>Returns false when shader rounding could put this texel on either side of a bucket boundary.</summary>
	bool InRange( System.Numerics.Vector4 color, bool red, float min, float max, out bool inRange )
	{
		var luminance = red ? color.X * (0.2125f + 0.7154f + 0.0721f) : color.X * 0.2125f + color.Y * 0.7154f + color.Z * 0.0721f;
		inRange = false;
		if ( LogLuminance )
		{
			if ( luminance == 0.0f ) return true;
			luminance = MathF.Log2( MathF.Max( 0.0001f, luminance ) );
		}

		const float Margin = 1.0f / 1024.0f;
		if ( MathF.Abs( luminance - min ) <= Margin * MathF.Max( 1.0f, MathF.Abs( min ) ) ) return false;
		if ( MathF.Abs( luminance - max ) <= Margin * MathF.Max( 1.0f, MathF.Abs( max ) ) ) return false;
		inRange = luminance >= min && luminance <= max;
		return true;
	}

	readonly ShaderAttributes drawAttributes = new();

	static float Lerp( float f1, float f2, float i1, float i2, float x ) => f1 + (f2 - f1) * (x - i1) / (i2 - i1);

	static float Lerp( float t, float a, float b ) => a + (b - a) * t;

	/// <summary><c>VertexPos2DTex2D_t</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	readonly record struct QueryVertex( float X, float Y, float U, float V );

	static readonly VertexStreamLayout QueryLayout = new( 16,
		new VertexField( VertexSemantic.Position, 0, VertexFormat.Float2, 0 ),
		new VertexField( VertexSemantic.TexCoord, 0, VertexFormat.Float2, 8 ) );

	/// <summary>Start over at <paramref name="scale"/> (<c>ResetTonemappingScale</c>; 0 or less, between the min and max).</summary>
	public void Reset( float scale )
	{
		if ( scale <= 0.0f ) scale = (current.Min + current.Max) * 0.5f;
		currentScale = targetScale = shaderScale = scale;
		movingAverageValid = 0;
		if ( reserved >= 0 ) buckets[reserved] = reservedWas;
		reserved = -1;
		for ( int i = 0; i < Buckets; i++ )
		{
			buckets[i].Pixels = -1;
			buckets[i].IgnoreNext = buckets[i].State is State.FirstQueryInFlight or State.QueryInFlight;
		}
	}

	/// <summary>Reset exposure, timing and histogram history for a new view. Query pools with pending GPU writes are retired for the three-frame readback window.</summary>
	public void Restart()
	{
		if ( reserved >= 0 ) buckets[reserved] = reservedWas;
		reserved = -1;

		var latest = -1;
		for ( int i = 0; i < Buckets; i++ )
		{
			if ( buckets[i].State is State.FirstQueryInFlight or State.QueryInFlight ) latest = Math.Max( latest, buckets[i].FrameQueued );
		}

		if ( latest >= 0 && queryFrame <= latest + 2 )
		{
			retired.Add( (queries, latest + 3) );
			queries = TakeQueries();

			if ( retired.Count > MaxRetired )
			{
				retired[0].Queries.Dispose();
				retired.RemoveAt( 0 );
			}
		}

		currentScale = targetScale = shaderScale = 1;
		movingAverageValid = 0;
		movingAverage.AsSpan( 0, movingAverage.Length - 1 ).Fill( 1.0f );
		movingAverage[^1] = 0;
		lastTime = 0;
		for ( int i = 0; i < Buckets; i++ )
		{
			var (min, max) = (buckets[i].Min, buckets[i].Max);
			buckets[i] = new Bucket { Pixels = -1, Min = min, Max = max };
		}
	}

	// DoneFrom is the first query frame in which a retired pool can be reused.
	readonly List<(OcclusionQueries Queries, int DoneFrom)> retired = new();
	const int MaxRetired = 4;

	/// <summary>Total pools allocated, including the initial pool.</summary>
	internal int QueryPoolsMade { get; private set; } = 1;

	OcclusionQueries TakeQueries()
	{
		for ( int i = 0; i < retired.Count; i++ )
		{
			if ( queryFrame < retired[i].DoneFrom ) continue;
			var pool = retired[i].Queries;
			retired.RemoveAt( i );
			return pool;
		}

		QueryPoolsMade++;
		return gpu.CreateOcclusionQueries( Buckets );
	}

	static float Choose( float value, float fallback ) => value >= 0 ? value : fallback;

	void UpdateParameters()
	{
		current.Min = Choose( overrides.Min, Defaults.Min );
		current.Max = Choose( overrides.Max, Defaults.Max );
		if ( current.Max < current.Min ) current.Max = current.Min;

		current.PercentTarget = Choose( overrides.PercentTarget, Defaults.PercentTarget );
		current.PercentTarget = MathF.Min( current.PercentTarget, (0.99f - 0.0175f - 0.05f) * 100.0f );
		current.PercentBrightPixels = Choose( overrides.PercentBrightPixels, Defaults.PercentBrightPixels );
		current.MinAverageLuminance = Choose( overrides.MinAverageLuminance, Defaults.MinAverageLuminance );
		current.MinAverageLuminance = MathF.Min( current.MinAverageLuminance, current.PercentTarget );

		current.Rate = Choose( overrides.Rate, Defaults.Rate );
		current.AccelerateDown = Choose( overrides.AccelerateDown, Defaults.AccelerateDown );
		current.SpeedUp = Choose( overrides.SpeedUp, Defaults.SpeedUp );
		current.SpeedDown = Choose( overrides.SpeedDown, Defaults.SpeedDown );
		current.Compensation = Choose( overrides.Compensation, Defaults.Compensation );
		current.EvSmoothingRange = Choose( overrides.EvSmoothingRange, Defaults.EvSmoothingRange );
	}

	void UpdateBucketRanges()
	{
		Span<float> ranges = stackalloc float[17];
		if ( LogLuminance )
		{
			// Even steps of log luminance; the first bucket takes every darker pixel and the last every brighter one
			for ( int i = 0; i <= Buckets; i++ ) ranges[i] = Lerp( (float)i / (float)Buckets, LogHistogramMin, LogHistogramMax );
			ranges[0] = -float.MaxValue;
			ranges[Buckets] = float.MaxValue;
		}
		else
		{
			ReadOnlySpan<float> classic =
			[
				0.0f,
				current.MinAverageLuminance / 100.0f,
				current.MinAverageLuminance / 100.0f * 2.0f,
				current.PercentTarget / 100.0f - 0.0175f - 0.05f,
				current.PercentTarget / 100.0f - 0.0175f,
				current.PercentTarget / 100.0f + 0.0175f,
				current.PercentTarget / 100.0f + 0.0175f + 0.05f,
				0.99f,
				1.0f,
			];
			classic.CopyTo( ranges );
		}

		for ( int i = 0; i < Buckets; i++ )
		{
			// Only the minimum is clamped, so a classic bucket's maximum can fall below its minimum.
			if ( i > 0 ) ranges[i] = MathF.Max( ranges[i], ranges[i - 1] );
			buckets[i].Min = ranges[i];
			buckets[i].Max = ranges[i + 1];
		}
	}

	void ReceiveQueries()
	{
		for ( int i = 0; i < Buckets; i++ )
		{
			ref var bucket = ref buckets[i];
			if ( !bucket.Queried || bucket.State is not (State.FirstQueryInFlight or State.QueryInFlight) ) continue;
			if ( queryFrame <= bucket.FrameQueued + 2 ) continue;
			ulong pixels;
			if ( bucket.Known >= 0 ) (pixels, bucket.Known) = ((ulong)bucket.Known, -1);
			else if ( !queries.TryRead( i, out pixels ) ) continue;

			if ( !bucket.IgnoreNext ) bucket.Pixels = (int)(pixels * (ulong)Math.Max( bucket.Samples, 1 ));
			bucket.IgnoreNext = false;
			bucket.State = State.QueryDone;
		}
	}

	// Restore the bucket if its reservation expires before the draw.
	int reserved = -1;
	Bucket reservedWas;

	/// <summary>Reserves the frame's bucket before nested draws can choose one. Replaces any unused reservation and returns -1 if all queries are pending.</summary>
	public int Reserve()
	{
		if ( reserved >= 0 ) buckets[reserved] = reservedWas;
		reserved = PickBucket();
		if ( reserved < 0 ) return -1;

		reservedWas = buckets[reserved];
		Queue( reserved );
		return reserved;
	}

	int NextBucket()
	{
		var index = PickBucket();
		if ( index >= 0 ) Queue( index );
		return index;
	}

	int PickBucket()
	{
		for ( int i = 0; i < Buckets; i++ )
		{
			if ( buckets[i].State == State.Initial ) return i;
		}

		var oldest = -1;
		for ( int i = 0; i < Buckets; i++ )
		{
			if ( buckets[i].State == State.QueryDone && (oldest < 0 || buckets[i].FrameQueued < buckets[oldest].FrameQueued) ) oldest = i;
		}

		return oldest;
	}

	void Queue( int index )
	{
		ref var bucket = ref buckets[index];
		bucket.State = bucket.State == State.Initial ? State.FirstQueryInFlight : State.QueryInFlight;
		bucket.FrameQueued = queryFrame;
		bucket.Queried = true;
	}

	float BrightPercentile( float percentBrightPixels, float snapTarget = -1.0f )
	{
		var total = 0;
		for ( int i = 0; i < Buckets; i++ )
		{
			if ( buckets[i].Valid ) total += buckets[i].Pixels;
		}

		if ( total == 0 ) return -1.0f;

		float rangeTested = 0.0f, pixelsTested = 0.0f;
		for ( int i = Buckets - 1; i >= 0; i-- )
		{
			ref var bucket = ref buckets[i];
			if ( !bucket.Valid ) return -1.0f;

			var needed = (percentBrightPixels / 100.0f) - pixelsTested;
			var share = (float)bucket.Pixels / (float)total;
			var range = bucket.Max - bucket.Min;
			if ( share >= needed )
			{
				// Sticky: in the target's bucket, the scale stays where it is
				if ( snapTarget >= 0.0f && bucket.Min <= (snapTarget / 100.0f) && bucket.Max >= (snapTarget / 100.0f) )
					return snapTarget / 100.0f;

				var part = needed / share;
				var border = 1.0f - (rangeTested + (range * part));
				return MathF.Max( bucket.Min, MathF.Min( bucket.Max, border ) );
			}

			pixelsTested += share;
			rangeTested += range;
		}

		return -1.0f;
	}

	float ComputeTargetScale()
	{
		if ( LogLuminance ) return ComputeTargetLogLuminance();

		var location = BrightPercentile( current.PercentBrightPixels, current.PercentTarget );
		if ( location < 0.0f ) location = current.PercentTarget / 100.0f;
		location = MathF.Max( 0.001f, location );

		var target = (current.PercentTarget / 100.0f) / location;

		// Brighten more if half the pixels are darker than the minimum average
		var average = BrightPercentile( 50.0f );
		if ( average > 0.0f )
		{
			var target2 = (current.MinAverageLuminance / 100.0f) / average;
			if ( target2 > target ) target = target2;
		}

		target *= currentScale;
		var clamped = Clamp( target, current.Min, current.Max );
		return MathF.Max( 0.001f, clamped );
	}

	/// <summary>
	/// The exposure that maps the median of the log histogram to middle grey (<c>ComputeTargetExposureLogLuminance</c>):
	/// the median found between bucket centres, not against the current exposure.
	/// </summary>
	float ComputeTargetLogLuminance()
	{
		Span<float> accumulated = stackalloc float[Buckets];
		Span<float> logLuminance = stackalloc float[Buckets];
		var total = 0.0f;
		for ( int i = 0; i < Buckets; i++ )
		{
			logLuminance[i] = Lerp( ((float)i + 0.5f) / (float)Buckets, LogHistogramMin, LogHistogramMax );
			total += buckets[i].Pixels;
			accumulated[i] = total;
		}

		// The median (mat_tonemap_force_log_lum_min and max at their defaults, 0.5)
		const float rangeMin = 0.5f, rangeMax = 0.5f;
		var minCount = rangeMin * total;
		var maxCount = rangeMax * total;
		int minBucket = -1, maxBucket = -1;
		for ( int i = 0; i < Buckets; i++ )
		{
			if ( accumulated[i] >= minCount && minBucket == -1 ) minBucket = i;
			if ( accumulated[i] >= maxCount && maxBucket == -1 ) maxBucket = i;
		}

		var minLum = BucketLuminance( accumulated, logLuminance, minBucket, minCount );
		var maxLum = BucketLuminance( accumulated, logLuminance, maxBucket, maxCount );
		var midPoint = MathF.Pow( 2.0f, 0.5f * (maxLum + minLum) );
		return 0.18f / midPoint;
	}

	static float BucketLuminance( ReadOnlySpan<float> accumulated, ReadOnlySpan<float> logLuminance, int bucket, float count )
	{
		if ( bucket <= 0 ) return logLuminance[Math.Max( bucket, 0 )];
		var t = (count - accumulated[bucket - 1]) / (accumulated[bucket] - accumulated[bucket - 1]);
		return Lerp( t, logLuminance[bucket - 1], logLuminance[bucket] );
	}

	static float Clamp( float value, float min, float max ) => value < min ? min : value > max ? max : value;

	void CalculateScale( double time )
	{
		if ( lastTime == 0.0 ) lastTime = time;
		var frameTime = (float)(time - lastTime);
		lastTime = time;

		for ( int i = 0; i < Buckets; i++ )
		{
			if ( !buckets[i].Valid ) return;
		}

		var target = ComputeTargetScale();
		if ( !float.IsFinite( target ) ) return;

		if ( movingAverageValid < movingAverage.Length )
		{
			movingAverage[movingAverageValid++] = target;
		}
		else
		{
			for ( int i = 0; i < movingAverage.Length - 1; i++ ) movingAverage[i] = movingAverage[i + 1];
			movingAverage[^1] = target;
		}

		// Weighted towards the oldest and newest of the last ten targets
		if ( movingAverageValid == movingAverage.Length )
		{
			float average = 0.0f, weights = 0.0f;
			var middle = movingAverage.Length / 2;
			for ( int i = 0; i < movingAverage.Length; i++ )
			{
				var weight = Math.Abs( i - middle ) * (1.0f / (movingAverage.Length / 2));
				weights += weight;
				average += weight * movingAverage[i];
			}

			average *= 1.0f / weights;
			average = Clamp( average, current.Min, current.Max );
			if ( float.IsFinite( average ) ) targetScale = average;
		}
		else
		{
			targetScale = Clamp( target, current.Min, current.Max );
		}

		if ( current.Compensation > 0.0f ) targetScale *= current.Compensation;

		// Towards the target in f-stops a second
		var elapsed = MathF.Max( frameTime, 0.0f );
		var speed = current.SpeedUp * current.Rate;
		if ( speed == 0.0f )
		{
			currentScale = targetScale;
		}
		else
		{
			var rate = current.Rate;
			if ( targetScale < currentScale ) speed = current.SpeedDown;

			var currentEv = MathF.Log2( currentScale );
			var targetEv = MathF.Log2( targetScale );
			var delta = MathF.Abs( targetEv - currentEv );
			var half = delta * 0.5f;

			// Near the target, half the difference a second, for a smooth approach
			if ( delta < current.EvSmoothingRange && half < speed ) speed = half;
			if ( targetScale < currentScale ) speed = -speed;
			speed *= rate;

			currentScale = MathF.Pow( 2.0f, currentEv + speed * elapsed );

			currentScale = speed < 0.0f ? MathF.Max( currentScale, targetScale ) : MathF.Min( currentScale, targetScale );
			if ( !float.IsFinite( currentScale ) ) currentScale = targetScale;
		}

		shaderScale = currentScale;
	}

	/// <summary>Free the queries, retired ones too; the GPU must be done with them.</summary>
	public void Dispose()
	{
		queries.Dispose();
		foreach ( var (pool, _) in retired ) pool.Dispose();
		retired.Clear();
	}
}
