namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// Codes the spectrum of a frame band by band, each as a shape of unit energy. Reading and writing share it, because both
/// have to work out the bits left for each part the same way.
/// </summary>
sealed class BandCoder( RangeCoder coder )
{
	const int Bands = CeltMode.Bands;
	const int LongestBand = PulseCoder.LongestBand;
	const int NormSize = 8 * 78;

	readonly PulseCoder pulses = new();
	readonly float[] norm = new float[NormSize * 2];
	readonly float[] foldCopy = new float[LongestBand];
	readonly float[] order = new float[LongestBand];
	readonly float[][] saved = [new float[LongestBand], new float[LongestBand], new float[LongestBand], new float[LongestBand], new float[LongestBand]];
	readonly byte[] savedBytes = new byte[1275];

	// The frame being coded

	/// <summary>What the bands' coefficients become here, which reading needs, and writing to fold one band into another.</summary>
	bool rebuild;
	float[] amplitudes;
	bool canInvert;

	// The band being coded

	int band;
	int intensity;
	int spread;
	int resolution;
	int left;
	uint seed;

	/// <summary>-1 or 1 to round the angle between two channels down or up, 0 for the nearest.</summary>
	int rounding;
	bool avoidNoise;

	/// <summary>How a band is divided in two parts, by the angle their energies make.</summary>
	readonly record struct Split( bool Inverted, int Middle, int Side, int Difference, int Angle, int Used );

	/// <summary>How the frame is coded. Bits are in eighths.</summary>
	public ref struct Frame
	{
		public int Size;
		public int Start;
		public int End;
		public int Coded;
		public bool Transient;
		public int Spread;
		public bool Dual;
		public int Intensity;
		public ReadOnlySpan<int> Resolutions;
		public ReadOnlySpan<int> Bits;
		public int Total;
		public int Balance;

		/// <summary>Bands' amplitudes, the second channel's after the first's. Only writing needs them.</summary>
		public float[] Amplitudes;

		/// <summary>The sides of stereo can be out of phase, which folding them to mono loses.</summary>
		public bool CanInvert;
	}

	/// <summary>
	/// Codes every band of <paramref name="left"/> and <paramref name="right"/> (empty for mono). <paramref name="filled"/>
	/// gets which short blocks of each band have anything in them.
	/// </summary>
	public void Code( in Frame frame, Span<float> left, Span<float> right, Span<byte> filled, ref uint seed )
	{
		var edges = CeltMode.Edges;
		var many = 1 << frame.Size;
		var blocks = frame.Transient ? many : 1;
		var channels = right.IsEmpty ? 1 : 2;
		var dual = frame.Dual;
		var balance = frame.Balance;
		var tryBoth = coder.Encoding && channels == 2 && !dual;
		rebuild = !coder.Encoding || tryBoth;
		amplitudes = frame.Amplitudes;
		canInvert = frame.CanInvert;
		intensity = frame.Intensity;
		spread = frame.Spread;
		this.seed = seed;
		rounding = 0;
		avoidNoise = blocks > 1;

		var normStart = many * edges[frame.Start];
		var norm1 = norm.AsSpan( 0, NormSize );
		var norm2 = norm.AsSpan( NormSize, NormSize );
		var foldBand = 0;
		var moveFold = true;

		for ( var i = frame.Start; i < frame.End; i++ )
		{
			band = i;
			var last = i == frame.End - 1;
			var at = many * edges[i];
			var width = many * edges[i + 1] - at;
			var x = left.Slice( at, width );
			var y = channels == 2 ? right.Slice( at, width ) : default;
			var tell = coder.TellFraction;

			if ( i != frame.Start ) balance -= tell;
			this.left = frame.Total - tell - 1;
			var bits = 0;
			if ( i < frame.Coded )
			{
				var share = balance / Math.Min( 3, frame.Coded - i );
				bits = Math.Max( 0, Math.Min( 16383, Math.Min( this.left + 1, frame.Bits[i] + share ) ) );
			}

			if ( rebuild && (at - width >= many * edges[frame.Start] || i == frame.Start + 1) && (moveFold || foldBand == 0) ) foldBand = i;
			if ( i == frame.Start + 1 ) ExtendFold( frame, norm1, norm2, dual );

			resolution = frame.Resolutions[i];
			var foldAt = -1;
			uint filledX, filledY;
			if ( foldBand != 0 && (spread != 3 || blocks > 1 || resolution < 0) )
			{
				// Which bands the coefficients to fold from are in, never the same ones twice in one band
				foldAt = Math.Max( 0, many * edges[foldBand] - normStart - width );
				var from = foldBand;
				while ( many * edges[--from] > foldAt + normStart ) { }
				var to = foldBand - 1;
				while ( ++to < i && many * edges[to] < foldAt + normStart + width ) { }
				filledX = filledY = 0;
				for ( var j = from; j == from || j < to; j++ )
				{
					filledX |= filled[j * channels];
					filledY |= filled[j * channels + channels - 1];
				}
			}
			else filledX = filledY = (1u << blocks) - 1;

			if ( dual && i == frame.Intensity )
			{
				dual = false;
				if ( rebuild )
				{
					for ( var j = 0; j < at - normStart; j++ ) norm1[j] = .5f * (norm1[j] + norm2[j]);
				}
			}

			var fold1 = foldAt >= 0 ? norm1.Slice( foldAt, width ) : default;
			var out1 = last ? default : norm1.Slice( at - normStart, width );
			if ( dual )
			{
				var fold2 = foldAt >= 0 ? norm2.Slice( foldAt, width ) : default;
				var out2 = last ? default : norm2.Slice( at - normStart, width );
				filledX = One( x, bits / 2, blocks, fold1, frame.Size, out1, 1, filledX );
				filledY = One( y, bits / 2, blocks, fold2, frame.Size, out2, 1, filledY );
			}
			else if ( channels == 1 )
			{
				filledX = filledY = One( x, bits, blocks, fold1, frame.Size, out1, 1, filledX | filledY );
			}
			else if ( tryBoth && i < frame.Intensity )
			{
				filledX = filledY = BothWays( frame, x, y, bits, blocks, fold1, out1, filledX | filledY, norm1, norm2 );
			}
			else
			{
				rounding = 0;
				filledX = filledY = Two( x, y, bits, blocks, fold1, frame.Size, out1, filledX | filledY );
			}

			filled[i * channels] = (byte)filledX;
			filled[i * channels + channels - 1] = (byte)filledY;
			balance += frame.Bits[i] + tell;
			moveFold = bits > width << 3;
			avoidNoise = false;
		}
		seed = this.seed;
	}

	/// <summary>Gives the second band enough to fold from, when it's wider than the first.</summary>
	static void ExtendFold( in Frame frame, Span<float> norm1, Span<float> norm2, bool dual )
	{
		var edges = CeltMode.Edges;
		var first = edges[frame.Start + 1] - edges[frame.Start] << frame.Size;
		var second = edges[frame.Start + 2] - edges[frame.Start + 1] << frame.Size;
		if ( second <= first ) return;
		norm1.Slice( 2 * first - second, second - first ).CopyTo( norm1[first..] );
		if ( dual ) norm2.Slice( 2 * first - second, second - first ).CopyTo( norm2[first..] );
	}

	/// <summary>Codes a stereo band with the angle between its channels rounded down and up, and keeps the closer one.</summary>
	uint BothWays( in Frame frame, Span<float> x, Span<float> y, int bits, int blocks, Span<float> fold, Span<float> output, uint fill, Span<float> norm1, Span<float> norm2 )
	{
		// Louder channels matter more, but one that's much quieter not that much less
		var (weightX, weightY) = (amplitudes[band], amplitudes[band + Bands]);
		var least = Math.Min( weightX, weightY ) / 3;
		weightX += least;
		weightY += least;

		var width = x.Length;
		var beforeCoder = coder.Save();
		var (beforeLeft, beforeSeed) = (left, seed);
		var sourceX = saved[0].AsSpan( 0, width );
		var sourceY = saved[1].AsSpan( 0, width );
		x.CopyTo( sourceX );
		y.CopyTo( sourceY );

		rounding = -1;
		var filledDown = Two( x, y, bits, blocks, fold, frame.Size, output, fill );
		var closenessDown = weightX * Vectors.Dot( sourceX, x ) + weightY * Vectors.Dot( sourceY, y );

		var afterCoder = coder.Save();
		var (afterLeft, afterSeed) = (left, seed);
		var downX = saved[2].AsSpan( 0, width );
		var downY = saved[3].AsSpan( 0, width );
		var downOutput = saved[4].AsSpan( 0, output.Length );
		x.CopyTo( downX );
		y.CopyTo( downY );
		output.CopyTo( downOutput );
		var bytes = coder.Buffer.AsSpan( beforeCoder.Offset, beforeCoder.Storage - beforeCoder.Offset );
		bytes.CopyTo( savedBytes );

		coder.Restore( beforeCoder );
		(left, seed) = (beforeLeft, beforeSeed);
		sourceX.CopyTo( x );
		sourceY.CopyTo( y );
		if ( band == frame.Start + 1 ) ExtendFold( frame, norm1, norm2, false );

		rounding = 1;
		var filledUp = Two( x, y, bits, blocks, fold, frame.Size, output, fill );
		var closenessUp = weightX * Vectors.Dot( sourceX, x ) + weightY * Vectors.Dot( sourceY, y );
		rounding = 0;
		if ( closenessDown < closenessUp ) return filledUp;

		coder.Restore( afterCoder );
		(left, seed) = (afterLeft, afterSeed);
		downX.CopyTo( x );
		downY.CopyTo( y );
		downOutput.CopyTo( output );
		savedBytes.AsSpan( 0, bytes.Length ).CopyTo( bytes );
		return filledDown;
	}

	/// <summary>A band of a single coefficient is only a sign.</summary>
	void Sign( Span<float> x )
	{
		var negative = 0u;
		if ( left >= 8 )
		{
			negative = coder.Bits( x[0] < 0 ? 1u : 0, 1 );
			left -= 8;
		}
		if ( rebuild ) x[0] = negative != 0 ? -1 : 1;
	}

	/// <summary>Codes a band of both channels, as their middle and side.</summary>
	uint Two( Span<float> x, Span<float> y, int bits, int blocks, Span<float> fold, int size, Span<float> output, uint fill )
	{
		if ( x.Length == 1 )
		{
			Sign( x );
			Sign( y );
			if ( !output.IsEmpty ) output[0] = x[0];
			return 1;
		}

		var allFill = fill;
		var split = Divide( x, y, ref bits, blocks, blocks, size, true, ref fill );
		var (middle, side) = (split.Middle / 32768f, split.Side / 32768f);
		uint filled;
		if ( x.Length == 2 )
		{
			// The side is at a right angle to the middle, so its sign is all there is to know
			var sideBits = split.Angle is not (0 or 16384) ? 8 : 0;
			left -= split.Used + sideBits;
			var a = split.Angle > 8192 ? y : x;
			var b = split.Angle > 8192 ? x : y;
			var negative = 0u;
			if ( sideBits > 0 ) negative = coder.Bits( a[0] * b[1] - a[1] * b[0] < 0 ? 1u : 0, 1 );
			var sign = negative != 0 ? -1f : 1f;
			filled = One( a, bits - sideBits, blocks, fold, size, output, 1, allFill );
			b[0] = -sign * a[1];
			b[1] = sign * a[0];
			if ( rebuild )
			{
				for ( var i = 0; i < 2; i++ )
				{
					var (m, s) = (middle * x[i], side * y[i]);
					x[i] = m - s;
					y[i] = m + s;
				}
			}
		}
		else
		{
			var middleBits = Math.Max( 0, Math.Min( bits, (bits - split.Difference) / 2 ) );
			var sideBits = bits - middleBits;
			left -= split.Used;
			var before = left;
			if ( middleBits >= sideBits )
			{
				filled = One( x, middleBits, blocks, fold, size, output, 1, fill );
				var spare = middleBits - (before - left);
				if ( spare > 24 && split.Angle != 0 ) sideBits += spare - 24;
				filled |= One( y, sideBits, blocks, default, size, default, side, fill >> blocks );
			}
			else
			{
				filled = One( y, sideBits, blocks, default, size, default, side, fill >> blocks );
				var spare = sideBits - (before - left);
				if ( spare > 24 && split.Angle != 16384 ) middleBits += spare - 24;
				filled |= One( x, middleBits, blocks, fold, size, output, 1, fill );
			}
			if ( rebuild ) Merge( x, y, middle );
		}
		if ( rebuild && split.Inverted ) Vectors.Scale( y, -1, y );
		return filled;
	}

	/// <summary>Makes the left and right channels of a middle and a side.</summary>
	static void Merge( Span<float> x, Span<float> y, float middle )
	{
		var cross = middle * Vectors.Dot( y, x );
		var side = Vectors.Dot( y, y );
		var energyX = middle * middle + side - 2 * cross;
		var energyY = middle * middle + side + 2 * cross;
		if ( energyX < 6e-4f || energyY < 6e-4f )
		{
			x.CopyTo( y );
			return;
		}
		var (gainX, gainY) = (1 / MathF.Sqrt( energyX ), 1 / MathF.Sqrt( energyY ));
		for ( var i = 0; i < x.Length; i++ )
		{
			var (m, s) = (middle * x[i], y[i]);
			x[i] = gainX * (m - s);
			y[i] = gainY * (m + s);
		}
	}

	/// <summary>Codes a band of one channel. It can come from <paramref name="fold"/>, and is kept in <paramref name="output"/> for others to.</summary>
	uint One( Span<float> x, int bits, int blocks, Span<float> fold, int size, Span<float> output, float gain, uint fill )
	{
		if ( x.Length == 1 )
		{
			Sign( x );
			if ( !output.IsEmpty ) output[0] = x[0];
			return 1;
		}

		var width = x.Length;
		var longBlock = blocks == 1;
		var each = width / blocks;
		var change = resolution;
		var joined = Math.Max( change, 0 );
		if ( !fold.IsEmpty && (joined > 0 || (each & 1) == 0 && change < 0 || blocks > 1) )
		{
			fold.CopyTo( foldCopy );
			fold = foldCopy.AsSpan( 0, width );
		}

		// Joining short blocks tells frequencies apart better
		for ( var i = 0; i < joined; i++ )
		{
			ReadOnlySpan<byte> pairs = [0, 1, 1, 1, 2, 3, 3, 3, 2, 3, 3, 3, 2, 3, 3, 3];
			if ( coder.Encoding ) Haar( x, 1 << i );
			if ( !fold.IsEmpty ) Haar( fold, 1 << i );
			fill = (uint)(pairs[(int)fill & 15] | pairs[(int)(fill >> 4) & 15] << 2);
		}
		blocks >>= joined;
		each <<= joined;

		// And dividing them, moments
		var divided = 0;
		for ( ; (each & 1) == 0 && change < 0; change++ )
		{
			if ( coder.Encoding ) Haar( x, blocks );
			if ( !fold.IsEmpty ) Haar( fold, blocks );
			fill |= fill << blocks;
			blocks <<= 1;
			each >>= 1;
			divided++;
		}

		var interleaved = blocks > 1;
		if ( interleaved )
		{
			if ( coder.Encoding ) Reorder( x, blocks << joined, longBlock, true );
			if ( !fold.IsEmpty ) Reorder( fold, blocks << joined, longBlock, true );
		}
		var filled = Part( x, bits, blocks, fold, size, gain, fill );
		if ( !rebuild ) return filled;

		if ( interleaved ) Reorder( x, blocks << joined, longBlock, false );
		for ( var i = 0; i < divided; i++ )
		{
			blocks >>= 1;
			filled |= filled >> blocks;
			Haar( x, blocks );
		}
		for ( var i = 0; i < joined; i++ )
		{
			var doubled = 0u;
			for ( var bit = 0; bit < 4; bit++ )
			{
				if ( (filled >> bit & 1) != 0 ) doubled |= 3u << bit * 2;
			}
			filled = doubled;
			Haar( x, 1 << i );
		}
		blocks <<= joined;
		if ( !output.IsEmpty ) Vectors.Scale( x, MathF.Sqrt( width ), output );
		return filled & ((1u << blocks) - 1);
	}

	/// <summary>Codes part of a band: as two halves with more bits than pulses can use, or as pulses.</summary>
	uint Part( Span<float> x, int bits, int blocks, Span<float> fold, int size, float gain, uint fill )
	{
		var table = CeltMode.PulseBits[CeltMode.PulseIndex[(size + 1) * Bands + band]..];
		if ( size != -1 && bits > table[table[0]] + 12 && x.Length > 2 )
		{
			var half = x.Length / 2;
			var a = x[..half];
			var b = x[half..];
			var before = blocks;
			size--;
			if ( blocks == 1 ) fill = (fill & 1) | fill << 1;
			blocks = (blocks + 1) >> 1;
			var split = Divide( a, b, ref bits, blocks, before, size, false, ref fill );
			var difference = split.Difference;
			if ( before > 1 && (split.Angle & 0x3fff) != 0 )
			{
				// A quieter moment gets more than its share: less is masked before a loud one than after
				if ( split.Angle > 8192 ) difference -= difference >> (4 - size);
				else difference = Math.Min( 0, difference + (half << 3 >> (5 - size)) );
			}
			var bitsA = Math.Max( 0, Math.Min( bits, (bits - difference) / 2 ) );
			var bitsB = bits - bitsA;
			left -= split.Used;

			var foldA = fold.IsEmpty ? default : fold[..half];
			var foldB = fold.IsEmpty ? default : fold[half..];
			var (gainA, gainB) = (gain * (split.Middle / 32768f), gain * (split.Side / 32768f));
			var start = left;
			if ( bitsA >= bitsB )
			{
				var filled = Part( a, bitsA, blocks, foldA, size, gainA, fill );
				var spare = bitsA - (start - left);
				if ( spare > 24 && split.Angle != 0 ) bitsB += spare - 24;
				return filled | Part( b, bitsB, blocks, foldB, size, gainB, fill >> blocks ) << (before >> 1);
			}
			else
			{
				var filled = Part( b, bitsB, blocks, foldB, size, gainB, fill >> blocks ) << (before >> 1);
				var spare = bitsB - (start - left);
				if ( spare > 24 && split.Angle != 16384 ) bitsA += spare - 24;
				return filled | Part( a, bitsA, blocks, foldA, size, gainA, fill );
			}
		}

		var step = NearestPulses( table, bits );
		var cost = step == 0 ? 0 : table[step] + 1;
		left -= cost;
		while ( left < 0 && step > 0 )
		{
			left += cost;
			step--;
			cost = step == 0 ? 0 : table[step] + 1;
			left -= cost;
		}
		if ( step > 0 )
		{
			var count = step < 8 ? step : (8 + (step & 7)) << ((step >> 3) - 1);
			return coder.Encoding
				? pulses.Encode( coder, x, count, spread, blocks, gain, rebuild )
				: pulses.Decode( coder, x, count, spread, blocks, gain );
		}
		if ( !rebuild ) return 0;

		var all = (1u << blocks) - 1;
		fill &= all;
		if ( fill == 0 )
		{
			x.Clear();
			return 0;
		}
		for ( var i = 0; i < x.Length; i++ )
		{
			seed = Next( seed );
			x[i] = fold.IsEmpty ? (int)seed >> 20 : fold[i] + ((seed & 0x8000) != 0 ? 1 / 256f : -1 / 256f);
		}
		Normalize( x, gain );
		return fold.IsEmpty ? all : fill;
	}

	public static uint Next( uint seed ) => 1664525 * seed + 1013904223;

	public static void Normalize( Span<float> x, float gain )
	{
		var energy = 1e-15f + Vectors.Dot( x, x );
		Vectors.Scale( x, gain / MathF.Sqrt( energy ), x );
	}

	/// <summary>The number of pulses whose cost is closest to <paramref name="bits"/>.</summary>
	static int NearestPulses( ReadOnlySpan<byte> table, int bits )
	{
		var low = 0;
		int high = table[0];
		bits--;
		for ( var i = 0; i < 6; i++ )
		{
			var middle = (low + high + 1) >> 1;
			if ( table[middle] >= bits ) high = middle;
			else low = middle;
		}
		return bits - (low == 0 ? -1 : table[low]) <= table[high] - bits ? low : high;
	}

	/// <summary>Sums and differences of coefficients a stride apart, which trades frequency for time and back.</summary>
	public static void Haar( Span<float> x, int stride )
	{
		const float Scale = .70710678f;
		for ( var at = 0; at + 2 * stride <= x.Length; at += 2 * stride )
		{
			var a = x.Slice( at, stride );
			var b = x.Slice( at + stride, stride );
			for ( var i = 0; i < stride; i++ )
			{
				var (p, q) = (Scale * a[i], Scale * b[i]);
				a[i] = p + q;
				b[i] = p - q;
			}
		}
	}

	/// <summary>Puts coefficients of the same moment together, or back. One long block divided up has its moments out of order.</summary>
	void Reorder( Span<float> x, int stride, bool longBlock, bool apart )
	{
		ReadOnlySpan<byte> positions = [1, 0, 3, 0, 2, 1, 7, 0, 4, 3, 6, 1, 5, 2, 15, 0, 8, 7, 12, 3, 11, 4, 14, 1, 9, 6, 13, 2, 10, 5];
		var each = x.Length / stride;
		for ( var i = 0; i < stride; i++ )
		{
			var place = (longBlock ? positions[stride - 2 + i] : i) * each;
			if ( apart ) for ( var j = 0; j < each; j++ ) order[place + j] = x[j * stride + i];
			else for ( var j = 0; j < each; j++ ) order[j * stride + i] = x[place + j];
		}
		order.AsSpan( 0, each * stride ).CopyTo( x );
	}

	static int Multiply( int a, int b ) => (16384 + (short)a * (short)b) >> 15;

	static int Cosine( int x )
	{
		var square = (4096 + x * x) >> 13;
		return 1 + (32767 - square) + Multiply( square, -7651 + Multiply( square, 8277 + Multiply( -626, square ) ) );
	}

	/// <summary>The logarithm of a tangent, in 1/2048.</summary>
	static int LogTangent( int sine, int cosine )
	{
		var logCosine = RangeCoder.Log( (uint)cosine );
		var logSine = RangeCoder.Log( (uint)sine );
		cosine <<= 15 - logCosine;
		sine <<= 15 - logSine;
		return (logSine - logCosine) * 2048 + Multiply( sine, Multiply( sine, -2597 ) + 7932 ) - Multiply( cosine, Multiply( cosine, -2597 ) + 7932 );
	}

	static int SquareRoot( uint value )
	{
		var root = (uint)Math.Sqrt( value );
		return (int)root;
	}

	/// <summary>How finely the angle is coded.</summary>
	static int AngleSteps( int width, int bits, int offset, int cap, bool stereo )
	{
		ReadOnlySpan<short> powers = [16384, 17866, 19483, 21247, 23170, 25267, 27554, 30048];
		var freedom = 2 * width - 1;
		if ( stereo && width == 2 ) freedom--;
		var share = Math.Min( 64, Math.Min( bits - cap - 32, (bits + freedom * offset) / freedom ) );
		if ( share < 4 ) return 1;
		return ((powers[share & 7] >> (14 - (share >> 3))) + 1) >> 1 << 1;
	}

	/// <summary>Codes the angle between two parts of a band, which says how much of its energy and bits each has.</summary>
	Split Divide( Span<float> x, Span<float> y, ref int bits, int blocks, int blocksBefore, int size, bool stereo, ref uint fill )
	{
		var width = x.Length;
		var cap = CeltMode.LogWidth[band] + size * 8;
		var steps = AngleSteps( width, bits, (cap >> 1) - (stereo && width == 2 ? 16 : 4), cap, stereo );
		if ( stereo && band >= intensity ) steps = 1;
		var angle = coder.Encoding ? Angle( x, y, stereo ) : 0;
		var tell = coder.TellFraction;
		var inverted = false;
		if ( steps != 1 )
		{
			if ( coder.Encoding ) angle = RoundAngle( angle, steps, width, bits, stereo );
			angle = CodeAngle( angle, steps, blocksBefore, width, stereo ) * 16384 / steps;
			if ( coder.Encoding && stereo )
			{
				if ( angle == 0 ) ToMiddle( x, y );
				else ToMiddleAndSide( x, y );
			}
		}
		else if ( stereo )
		{
			if ( coder.Encoding )
			{
				inverted = angle > 8192 && canInvert;
				if ( inverted ) Vectors.Scale( y, -1, y );
				ToMiddle( x, y );
			}
			inverted = bits > 16 && left > 16 && coder.Flag( inverted, 2 ) && canInvert;
			angle = 0;
		}
		var used = coder.TellFraction - tell;
		bits -= used;

		var all = (1u << blocks) - 1;
		switch ( angle )
		{
			case 0:
				fill &= all;
				return new Split( inverted, 32767, 0, -16384, angle, used );
			case 16384:
				fill &= all << blocks;
				return new Split( inverted, 0, 32767, 16384, angle, used );
			default:
				var middle = Cosine( angle );
				var side = Cosine( 16384 - angle );
				return new Split( inverted, middle, side, Multiply( (width - 1) << 7, LogTangent( side, middle ) ), angle, used );
		}
	}

	static int Angle( ReadOnlySpan<float> x, ReadOnlySpan<float> y, bool stereo )
	{
		var (first, second) = (1e-15f, 1e-15f);
		if ( stereo )
		{
			for ( var i = 0; i < x.Length; i++ )
			{
				var (m, s) = (x[i] + y[i], x[i] - y[i]);
				first += m * m;
				second += s * s;
			}
		}
		else
		{
			first += Vectors.Dot( x, x );
			second += Vectors.Dot( y, y );
		}
		return (int)MathF.Floor( .5f + 16384 * .63662f * MathF.Atan2( MathF.Sqrt( second ), MathF.Sqrt( first ) ) );
	}

	int RoundAngle( int angle, int steps, int width, int bits, bool stereo )
	{
		if ( stereo && rounding != 0 )
		{
			// Leans to the ends, where one side is nothing
			var bias = angle > 8192 ? 32767 / steps : -32767 / steps;
			var down = Math.Min( steps - 1, Math.Max( 0, (angle * steps + bias) >> 14 ) );
			return rounding < 0 ? down : down + 1;
		}
		angle = (angle * steps + 8192) >> 14;
		if ( stereo || !avoidNoise || angle <= 0 || angle >= steps ) return angle;

		// A part that would get no bits is filled with noise, which is worse than nothing in it
		var exact = angle * 16384 / steps;
		var difference = Multiply( (width - 1) << 7, LogTangent( Cosine( 16384 - exact ), Cosine( exact ) ) );
		return difference > bits ? steps : difference < -bits ? 0 : angle;
	}

	int CodeAngle( int angle, int steps, int blocks, int width, bool stereo )
	{
		if ( stereo && width > 2 )
		{
			// More middle than side is three times as likely
			var middle = steps / 2;
			var total = (uint)(3 * (middle + 1) + middle);
			if ( !coder.Encoding )
			{
				var at = (int)coder.Decode( total );
				angle = at < (middle + 1) * 3 ? at / 3 : middle + 1 + (at - (middle + 1) * 3);
			}
			var low = angle <= middle ? 3 * angle : angle - 1 - middle + (middle + 1) * 3;
			var high = angle <= middle ? 3 * (angle + 1) : angle - middle + (middle + 1) * 3;
			if ( coder.Encoding ) coder.Encode( (uint)low, (uint)high, total );
			else coder.Accept( (uint)low, (uint)high, total );
			return angle;
		}
		if ( blocks > 1 || stereo ) return (int)coder.Uniform( (uint)angle, (uint)steps + 1 );

		// Halves of one moment are the more likely the more alike they are
		var half = steps >> 1;
		var all = (half + 1) * (half + 1);
		if ( !coder.Encoding )
		{
			var at = (int)coder.Decode( (uint)all );
			angle = at < half * (half + 1) >> 1
				? (SquareRoot( 8 * (uint)at + 1 ) - 1) >> 1
				: (2 * (steps + 1) - SquareRoot( 8 * (uint)(all - at - 1) + 1 )) >> 1;
		}
		var share = angle <= half ? angle + 1 : steps + 1 - angle;
		var before = angle <= half ? angle * (angle + 1) >> 1 : all - ((steps + 1 - angle) * (steps + 2 - angle) >> 1);
		if ( coder.Encoding ) coder.Encode( (uint)before, (uint)(before + share), (uint)all );
		else coder.Accept( (uint)before, (uint)(before + share), (uint)all );
		return angle;
	}

	/// <summary>Leaves the first channel with both, by how loud each is.</summary>
	void ToMiddle( Span<float> x, Span<float> y )
	{
		var (a, b) = (amplitudes[band], amplitudes[band + Bands]);
		var scale = 1 / (1e-15f + MathF.Sqrt( 1e-15f + a * a + b * b ));
		a *= scale;
		b *= scale;
		for ( var i = 0; i < x.Length; i++ ) x[i] = a * x[i] + b * y[i];
	}

	static void ToMiddleAndSide( Span<float> x, Span<float> y )
	{
		for ( var i = 0; i < x.Length; i++ )
		{
			var (l, r) = (.70710678f * x[i], .70710678f * y[i]);
			x[i] = l + r;
			y[i] = r - l;
		}
	}
}
