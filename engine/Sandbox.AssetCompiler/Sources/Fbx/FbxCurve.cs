namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>One animated number: keys over time, in seconds, and how it goes from each to the next.</summary>
sealed class FbxCurve
{
	const float DefaultWeight = 0.333333f;

	/// <summary>A step isn't instant when it's sampled: it takes this long.</summary>
	const double StepTime = 0.001;

	enum Between { Constant, ConstantNext, Linear, Cubic }

	enum Beyond { Constant, Slope, Repeat, Mirror, RepeatRelative }

	/// <summary>Tangents are how far their handle is from the key.</summary>
	struct Key
	{
		public double Time, Value;
		public Between Between;
		public float LeftTime, LeftValue, RightTime, RightValue;
	}

	Key[] keys = [];
	(Beyond Mode, int Repeats) before, after;

	public bool IsEmpty => keys.Length == 0;

	public double At( double time, double fallback )
	{
		if ( keys.Length == 0 ) return fallback;
		if ( keys.Length == 1 ) return keys[0].Value;
		return time < keys[0].Time || time > keys[^1].Time ? Outside( time ) : Inside( time );
	}

	double Inside( double time )
	{
		// The first key after it
		var low = 0;
		var high = keys.Length;
		while ( low < high )
		{
			var middle = (low + high) >>> 1;
			if ( keys[middle].Time <= time ) low = middle + 1;
			else high = middle;
		}
		if ( low == 0 ) return keys[0].Value;
		if ( low == keys.Length ) return keys[^1].Value;

		ref readonly var from = ref keys[low - 1];
		ref readonly var to = ref keys[low];
		if ( from.Time == time ) return from.Value;

		var length = to.Time - from.Time;
		var t = (time - from.Time) / length;
		switch ( from.Between )
		{
			case Between.Constant:
				return to.Time - time < StepTime ? Mix( from.Value, to.Value, 1 - (to.Time - time) / Math.Min( StepTime, length ) ) : from.Value;
			case Between.ConstantNext:
				return time - from.Time < StepTime ? Mix( from.Value, to.Value, (time - from.Time) / Math.Min( StepTime, length ) ) : to.Value;
			case Between.Linear:
				return Mix( from.Value, to.Value, t );
			default:
				t = SolveBezier( from.RightTime / length, 1 - to.LeftTime / length, t );
				var u = 1 - t;
				return u * u * u * from.Value + 3 * (u * u * t * (from.Value + from.RightValue) + u * t * t * (to.Value - to.LeftValue)) + t * t * t * to.Value;
		}
	}

	static double Mix( double a, double b, double t ) => a * (1 - t) + b * t;

	/// <summary>Where on a Bézier from 0 to 1 with these handles x is.</summary>
	static double SolveBezier( double x1, double x2, double x )
	{
		var a = 3 * x1 - 3 * x2 + 1;
		var b = 3 * x2 - 6 * x1;
		var c = 3 * x1;
		var t = x;
		for ( var i = 0; i < 11; i++ )
		{
			var error = ((a * t + b) * t + c) * t - x;
			if ( Math.Abs( error ) <= 8.9e-16 ) break;

			var slope = (3 * a * t + 2 * b) * t + c;
			if ( slope == 0 ) break;
			t -= error / slope;
		}
		return t;
	}

	double Outside( double time )
	{
		var isBefore = time < keys[0].Time;
		ref readonly var key = ref isBefore ? ref keys[0] : ref keys[^1];
		var (mode, repeats) = isBefore ? before : after;
		if ( mode == Beyond.Constant ) return key.Value;
		if ( mode == Beyond.Slope )
		{
			var (run, rise) = isBefore ? (key.RightTime, key.RightValue) : (key.LeftTime, key.LeftValue);
			return run > 0 ? key.Value + rise * ((time - key.Time) / run) : key.Value;
		}

		var duration = keys[^1].Time - keys[0].Time;
		if ( repeats == 0 || duration < 1e-9 ) return key.Value;

		// Whole times over and what's left, which is snapped so that the end of a loop doesn't become its start by rounding
		var past = isBefore ? keys[0].Time - time : time - keys[^1].Time;
		var turns = Math.Floor( past / duration + 1e-9 );
		var rest = Math.Max( past - turns * duration, 0 );
		if ( repeats > 0 && turns >= repeats )
		{
			turns = repeats - 1;
			rest = duration;
		}
		if ( mode == Beyond.Mirror && turns % 2 == 0 ) rest = duration - rest;
		if ( isBefore ) rest = duration - rest;

		var value = Inside( keys[0].Time + rest );
		if ( mode == Beyond.RepeatRelative ) value += (keys[^1].Value - keys[0].Value) * (turns + 1) * (isBefore ? -1 : 1);
		return value;
	}

	/// <summary>A 7.0 or later AnimationCurve.</summary>
	public static FbxCurve Read( FbxNode node, double ticksPerSecond, bool attributesAreBits )
	{
		const int cubic = 0x8, tcb = 0x200, user = 0x400, constant = 0x2, constantNext = 0x100, weightedRight = 0x1000000, weightedNextLeft = 0x2000000;

		var curve = new FbxCurve { before = ReadBeyond( node.Find( "Pre-Extrapolation" ) ), after = ReadBeyond( node.Find( "Post-Extrapolation" ) ) };
		var times = node.ChildNumbers<long>( "KeyTime" ) ?? [];
		var values = node.ChildNumbers<double>( "KeyValueFloat" ) ?? [];
		if ( times.Length != values.Length ) throw new InvalidDataException( "An animation curve is damaged" );
		if ( times.Length == 0 ) return curve;

		// Keys that follow each other with the same flags and tangents share them
		var flags = node.ChildNumbers<int>( "KeyAttrFlags" ) ?? [];
		var counts = node.ChildNumbers<int>( "KeyAttrRefCount" ) ?? [];
		var attributes = attributesAreBits
			? Array.ConvertAll( node.ChildNumbers<long>( "KeyAttrDataFloat" ) ?? [], x => BitConverter.Int32BitsToSingle( (int)x ) )
			: node.ChildNumbers<float>( "KeyAttrDataFloat" ) ?? [];
		if ( flags.Length != counts.Length || attributes.Length < counts.Length * 4 ) throw new InvalidDataException( "An animation curve is damaged" );

		var keys = curve.keys = new Key[times.Length];
		for ( var i = 0; i < keys.Length; i++ )
		{
			keys[i].Time = times[i] / ticksPerSecond;
			keys[i].Value = values[i];
		}

		var run = 0;
		var left = counts.Length > 0 ? counts[0] : 0;
		var side = (Slope: 0f, Weight: DefaultWeight);
		for ( var i = 0; i < keys.Length; i++ )
		{
			while ( left <= 0 )
			{
				if ( ++run >= counts.Length ) throw new InvalidDataException( "An animation curve is damaged" );
				left = counts[run];
			}
			left--;

			var flag = flags[run];
			var data = attributes.AsSpan( run * 4, 4 );
			var leftSide = side;
			var right = (Slope: data[0], Weight: DefaultWeight);
			side = (data[1], DefaultWeight);

			// Both weights share a value, as fixed point
			var weights = BitConverter.SingleToUInt32Bits( data[2] );
			if ( (flag & weightedRight) != 0 ) right.Weight = (weights & 0xffff) * 0.0001f;
			if ( (flag & weightedNextLeft) != 0 ) side.Weight = (weights >> 16) * 0.0001f;

			if ( (flag & constant) != 0 )
			{
				keys[i].Between = (flag & constantNext) != 0 ? Between.ConstantNext : Between.Constant;
				right = side = (0, DefaultWeight);
			}
			else if ( (flag & cubic) == 0 )
			{
				keys[i].Between = Between.Linear;
				right = side = (SlopeAfter( keys, i ), DefaultWeight);
			}
			else
			{
				keys[i].Between = Between.Cubic;
				if ( (flag & tcb) != 0 )
				{
					(leftSide.Slope, right.Slope) = TensionContinuityBias( keys, i, data[0], data[1], data[2] );
					side = (0, DefaultWeight);
				}
				else if ( (flag & user) == 0 )
				{
					// What's in place of the slopes is a bias, which both sides share unless the tangent is broken
					var isLast = i == keys.Length - 1;
					var isShared = i == 0 || isLast || Math.Abs( leftSide.Slope + right.Slope ) <= 0.0001f;
					var leftBias = isShared && !isLast ? right.Slope : -leftSide.Slope;
					leftSide.Slope = AutoSlope( keys, i, leftSide.Weight, right.Weight, leftBias, flag );
					right.Slope = isShared ? leftSide.Slope : AutoSlope( keys, i, leftSide.Weight, right.Weight, right.Slope, flag );
				}
			}
			SetHandles( keys, i, leftSide, right );
		}
		return curve;
	}

	/// <summary>
	/// A channel of a take, as files before 7.0 have them: every key's time, value, kind and tangents one after the other,
	/// with letters saying what's next.
	/// </summary>
	public static FbxCurve ReadLegacy( FbxNode node, double ticksPerSecond )
	{
		var curve = new FbxCurve { before = ReadBeyond( node.Find( "Pre-Extrapolation" ) ), after = ReadBeyond( node.Find( "Post-Extrapolation" ) ) };
		var data = node.ChildNumbers<double>( "Key" ) ?? [];
		var version = node.Find( "KeyVer" )?.Integer( 0 ) ?? 0;
		if ( version <= 0 ) version = 4005;
		var keys = new List<Key>();
		var sides = new List<((float Slope, float Weight) Right, (float Slope, float Weight) NextLeft, bool Auto)>();
		var at = 0;

		double Take() => at < data.Length ? data[at++] : throw new InvalidDataException( "An animation curve is damaged" );

		while ( at < data.Length )
		{
			var key = new Key { Time = Take() / ticksPerSecond, Value = Take() };
			var right = (Slope: 0f, Weight: DefaultWeight);
			var nextLeft = right;
			var auto = false;
			switch ( (char)Take() )
			{
				case 'L':
					key.Between = Between.Linear;
					break;
				case 'C':
					key.Between = version >= 4004 && Take() == 'n' ? Between.ConstantNext : Between.Constant;
					break;
				case 'U':
					key.Between = Between.Cubic;
					var weights = 1;
					switch ( (char)Take() )
					{
						case 's' or 'b':
							right.Slope = (float)Take();
							nextLeft.Slope = (float)Take();
							if ( version == 4003 ) weights = 0;
							break;
						case 'a':
							auto = true;
							if ( version <= 4004 ) weights = 0;
							break;
						case 'p' or 'q':
							auto = true;
							at += 2;
							weights = version <= 4004 ? 1 : 2;
							break;
						case 't':
							auto = true;
							at += 3;
							weights = 0;
							break;
						case 'd':
							auto = true;
							at++;
							break;
						default: throw new InvalidDataException( "An animation curve has a kind of tangent nothing reads" );
					}
					for ( ; weights > 0; weights-- )
					{
						switch ( (char)Take() )
						{
							case 'n' or 'c':
								break;
							case 'a':
								right.Weight = (float)Take();
								nextLeft.Weight = (float)Take();
								break;
							case 'l':
								nextLeft.Weight = (float)Take();
								break;
							case 'r':
								right.Weight = (float)Take();
								break;
							default: throw new InvalidDataException( "An animation curve has a kind of tangent nothing reads" );
						}
					}
					break;
				default: throw new InvalidDataException( "An animation curve has a kind of key nothing reads" );
			}
			keys.Add( key );
			sides.Add( (right, nextLeft, auto) );
		}

		var all = curve.keys = [.. keys];
		var left = (Slope: 0f, Weight: DefaultWeight);
		for ( var i = 0; i < all.Length; i++ )
		{
			const int clampProgressive = 0x4000, timeIndependent = 0x2000;

			var (right, nextLeft, auto) = sides[i];
			if ( auto ) left.Slope = right.Slope = i > 0 ? AutoSlope( all, i, left.Weight, right.Weight, 0, clampProgressive | timeIndependent ) : 0;
			if ( all[i].Between == Between.Linear ) right.Slope = nextLeft.Slope = SlopeAfter( all, i );
			SetHandles( all, i, left, right );
			left = nextLeft;
		}
		return curve;
	}

	static void SetHandles( Key[] keys, int i, (float Slope, float Weight) left, (float Slope, float Weight) right )
	{
		// The first key's is from time 0, which only going on in a straight line before it would use
		var previous = i > 0 ? keys[i - 1].Time : 0;
		if ( keys[i].Time > previous )
		{
			keys[i].LeftTime = (float)(left.Weight * (keys[i].Time - previous));
			keys[i].LeftValue = keys[i].LeftTime * left.Slope;
		}
		if ( i + 1 < keys.Length && keys[i + 1].Time > keys[i].Time )
		{
			keys[i].RightTime = (float)(right.Weight * (keys[i + 1].Time - keys[i].Time));
			keys[i].RightValue = keys[i].RightTime * right.Slope;
		}
	}

	static float SlopeAfter( Key[] keys, int i ) => i + 1 < keys.Length && keys[i + 1].Time > keys[i].Time ? (float)((keys[i + 1].Value - keys[i].Value) / (keys[i + 1].Time - keys[i].Time)) : 0;

	static (float Left, float Right) TensionContinuityBias( Key[] keys, int i, double tension, double continuity, double bias )
	{
		var before = i > 0 ? SlopeAfter( keys, i - 1 ) : 0;
		var after = SlopeAfter( keys, i );
		var isEnd = i == 0 || i == keys.Length - 1 || keys[i].Time <= keys[i - 1].Time || keys[i + 1].Time <= keys[i].Time;
		var factor = (isEnd ? 1 : 0.5) * (1 - tension);
		return (
			(float)(factor * ((1 + bias) * (1 - continuity) * before + (1 - bias) * (1 + continuity) * after)),
			(float)(factor * ((1 + bias) * (1 + continuity) * before + (1 - bias) * (1 - continuity) * after)));
	}

	/// <summary>The tangent an animation program gives a key that's left to it, from the keys around it.</summary>
	/// <param name="bias">Percent towards the next key, or the previous one when negative. Past 500 it steepens.</param>
	static float AutoSlope( Key[] keys, int i, float leftWeight, float rightWeight, float bias, int flags )
	{
		const int clamp = 0x1000, timeIndependent = 0x2000, clampProgressive = 0x4000;

		var value = keys[i].Value;
		var time = keys[i].Time;
		var hasLeft = i > 0 && time > keys[i - 1].Time;
		var hasRight = i + 1 < keys.Length && keys[i + 1].Time > time;
		if ( !hasLeft && !hasRight ) return 0;

		var steepness = Math.Abs( bias ) / 100.0;
		var extra = Math.Max( steepness - 5, 0 );
		extra = extra * extra * 40;

		if ( !hasLeft || !hasRight )
		{
			if ( (flags & clampProgressive) != 0 ) return 0;

			var other = keys[hasLeft ? i - 1 : i + 1];
			if ( (flags & clamp) != 0 && other.Value == value ) return 0;
			var end = (value - other.Value) / (time - other.Time);
			if ( (flags & timeIndependent) == 0 ) end += Math.CopySign( extra, bias );
			return (float)end;
		}

		var previous = keys[i - 1];
		var next = keys[i + 1];
		if ( (flags & clamp) != 0 && (previous.Value == value || next.Value == value) ) return 0;

		var slope = (next.Value - previous.Value) / (next.Time - previous.Time);
		if ( (flags & timeIndependent) == 0 )
		{
			var left = (value - previous.Value) / (time - previous.Time);
			var right = (next.Value - value) / (next.Time - time);
			slope = slope * 0.5 + Mix( left, right, (time - previous.Time) / (next.Time - previous.Time) ) * 0.5;
			if ( steepness > 0.0001 )
			{
				var target = bias > 0 ? right : left;
				var change = target - slope;
				slope = slope * (1 - steepness) + target * steepness;
				slope += Math.CopySign( extra, Math.Abs( change ) > 0.00001 ? change : bias );
			}
		}

		// Never so steep that it goes past either key
		if ( (flags & clampProgressive) != 0 )
		{
			var sign = slope >= 0 ? 1 : -1;
			var most = Math.Min( Limit( value - previous.Value, leftWeight * (time - previous.Time) ), Limit( next.Value - value, rightWeight * (next.Time - time) ) );
			slope = sign * Math.Min( sign * slope, most );

			double Limit( double rise, double run ) => run > 0 && sign * rise / run is > 0 and var limit ? limit : 0;
		}
		return (float)slope;
	}

	static (Beyond, int) ReadBeyond( FbxNode node )
	{
		if ( node?.Find( "Type" ) is not { } type ) return default;

		// Text files have the letter's number, and some have it in quotes
		var letter = type.Text( 0 ) is { Length: > 0 } text ? text[0] : (char)type.Integer( 0 );
		var mode = letter switch
		{
			'A' => Beyond.RepeatRelative,
			'K' => Beyond.Slope,
			'M' => Beyond.Mirror,
			'R' => Beyond.Repeat,
			_ => Beyond.Constant,
		};
		return (mode, (int)Math.Max( node.Find( "Repetition" )?.Integer( 0, -1 ) ?? -1, -1 ));
	}
}
