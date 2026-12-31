using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>Joins the 32 frequency bands of a channel into samples.</summary>
sealed class Mp3Synthesis
{
	public const int Bands = 32;

	const int Slots = 16;

	static readonly float[] Window = MakeWindow();

	/// <summary>
	/// The even values of the transform from sums of bands, 16 for each, then the odd ones from differences.
	/// </summary>
	static readonly float[] Turns = MakeTurns();

	/// <summary>What the bands were for the last 16 slots, turned into 64 values each.</summary>
	readonly float[] history = new float[Slots * 64];

	int newest;

	static float[] MakeWindow()
	{
		var window = new float[512];
		for ( var i = 0; i <= 256; i++ )
		{
			var value = Mp3Tables.Window[i] / 65536f;
			window[i] = value;
			if ( i > 0 ) window[512 - i] = i % 64 == 0 ? value : -value;
		}
		return window;
	}

	static float[] MakeTurns()
	{
		var turns = new float[2 * 16 * 16];
		for ( var odd = 0; odd < 2; odd++ )
		{
			for ( var band = 0; band < 16; band++ )
			{
				for ( var i = 0; i < 16; i++ )
				{
					turns[(odd * 16 + band) * 16 + i] = (float)Math.Cos( (32 + 2 * i + odd) * (2 * band + 1) * Math.PI / 64 );
				}
			}
		}
		return turns;
	}

	public void Clear() => Array.Clear( history );

	/// <summary>Adds a value of each band, which gives 32 samples.</summary>
	public void Add( ReadOnlySpan<float> bands, Span<float> samples )
	{
		newest = (newest + Slots - 1) % Slots;
		Turn( bands, history.AsSpan( newest * 64, 64 ) );

		var window = MemoryMarshal.Cast<float, Vector<float>>( Window.AsSpan() );
		var past = MemoryMarshal.Cast<float, Vector<float>>( history.AsSpan() );
		var made = MemoryMarshal.Cast<float, Vector<float>>( samples[..Bands] );
		var wide = made.Length;
		for ( var i = 0; i < wide; i++ )
		{
			var sum = Vector<float>.Zero;
			for ( var slot = 0; slot < Slots; slot++ )
			{
				sum += window[slot * wide + i] * past[(((newest + slot) % Slots) * 2 + (slot & 1)) * wide + i];
			}
			made[i] = sum;
		}
	}

	static void Turn( ReadOnlySpan<float> bands, Span<float> values )
	{
		// Bands from the top differ from those from the bottom only in the sign of every other value
		Span<float> halves = stackalloc float[32];
		for ( var i = 0; i < 16; i++ )
		{
			halves[i] = bands[i] + bands[31 - i];
			halves[16 + i] = bands[i] - bands[31 - i];
		}

		// Values 16 to 47, the even ones first
		Span<float> middle = stackalloc float[32];
		var turns = MemoryMarshal.Cast<float, Vector<float>>( Turns.AsSpan() );
		var made = MemoryMarshal.Cast<float, Vector<float>>( middle );
		var wide = made.Length / 2;
		for ( var odd = 0; odd < 2; odd++ )
		{
			for ( var i = 0; i < wide; i++ )
			{
				var sum = Vector<float>.Zero;
				for ( var band = 0; band < 16; band++ ) sum += turns[(odd * 16 + band) * wide + i] * halves[odd * 16 + band];
				made[odd * wide + i] = sum;
			}
		}

		// The rest mirror those
		for ( var i = 0; i < 16; i++ )
		{
			values[16 + 2 * i] = middle[i];
			values[17 + 2 * i] = middle[16 + i];
		}
		for ( var i = 0; i < 16; i++ ) values[i] = -values[32 - i];
		for ( var i = 49; i < 64; i++ ) values[i] = values[96 - i];
		var total = 0f;
		for ( var i = 0; i < 16; i++ ) total += halves[i];
		values[48] = -total;
	}
}
