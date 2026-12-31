using static Sandbox.AssetCompiler.Sounds.Opus.FixedPoint;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Brings SILK's samples up to 48 kHz, late by as much as every other part of Opus is.</summary>
sealed class SilkUpsampler
{
	const int Reach = 8;

	static ReadOnlySpan<int> Even => [1746, 14986, 39083];
	static ReadOnlySpan<int> Odd => [6854, 25769, 55542];

	int rate;
	int delay;
	readonly short[] late = new short[16];
	readonly int[] even = new int[3];
	readonly int[] odd = new int[3];
	readonly short[] doubled = new short[Reach + 2 * SilkChannel.LongestFrame];

	/// <param name="rate">Of the samples it's given, in kHz.</param>
	public void Start( int rate )
	{
		this.rate = rate;
		delay = rate switch { 8 => 0, 12 => 4, _ => 7 };
		late.AsSpan().Clear();
		even.AsSpan().Clear();
		odd.AsSpan().Clear();
		doubled.AsSpan().Clear();
	}

	public void CopyFrom( SilkUpsampler other )
	{
		(rate, delay) = (other.rate, other.delay);
		other.late.CopyTo( late, 0 );
		other.even.CopyTo( even, 0 );
		other.odd.CopyTo( odd, 0 );
		other.doubled.CopyTo( doubled, 0 );
	}

	/// <summary>Writes every <paramref name="stride"/>th of <paramref name="output"/>, from -1 to 1.</summary>
	public void Process( ReadOnlySpan<short> input, Span<float> output, int stride )
	{
		for ( var i = 0; i < input.Length; i++ )
		{
			var x = (i < delay ? late[i] : input[i - delay]) << 10;
			doubled[Reach + 2 * i] = Pass( x, even, Even );
			doubled[Reach + 2 * i + 1] = Pass( x, odd, Odd );
		}
		input[^delay..].CopyTo( late );

		for ( var i = 0; i < input.Length * 48 / rate; i++ )
		{
			var (at, part) = Math.DivRem( i * 2 * rate, 48 );
			part /= 4;
			var before = SilkTables.Between.Slice( part * 4, 4 );
			var after = SilkTables.Between.Slice( (11 - part) * 4, 4 );
			var sum = 0;
			for ( var j = 0; j < 4; j++ ) sum += doubled[at + j] * before[j] + doubled[at + 7 - j] * after[j];
			output[i * stride] = To16( Round( sum, 15 ) ) / 32768f;
		}
		doubled.AsSpan( 2 * input.Length, Reach ).CopyTo( doubled );
	}

	/// <summary>Three filters that only delay, by different amounts for even and odd samples.</summary>
	static short Pass( int x, int[] state, ReadOnlySpan<int> weights )
	{
		for ( var i = 0; i < 3; i++ )
		{
			var step = (int)((long)(x - state[i]) * weights[i] >> 16);
			var result = state[i] + step;
			state[i] = x + step;
			x = result;
		}
		return To16( Round( x, 10 ) );
	}
}
