namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>What the format fixes about CELT, the part of Opus that codes a frame's spectrum in bands.</summary>
static class CeltMode
{
	public const int Bands = 21;

	/// <summary>Samples one frame fades into the next over.</summary>
	public const int Overlap = 120;

	/// <summary>Samples in the shortest frame. The others are 2, 4 and 8 times as long.</summary>
	public const int ShortFrame = 120;

	public const int LongestFrame = ShortFrame * 8;

	public const float PreEmphasis = 0.85000610f;

	/// <summary>A band's fine energy has at most this many bits.</summary>
	public const int MaxFineBits = 8;

	/// <summary>Where each band starts, in coefficients of the shortest frame.</summary>
	public static ReadOnlySpan<short> Edges =>
	[
		0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 20, 24, 28, 34, 40, 48, 60, 78, 100,
	];

	/// <summary>Bits for each band in 1/32 per coefficient, from the least quality to the most.</summary>
	public static ReadOnlySpan<byte> Allocation =>
	[
		0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 90, 80, 75, 69, 63, 56, 49, 40, 34, 29, 20, 18, 10, 0, 0, 0,
		0, 0, 0, 0, 0, 110, 100, 90, 84, 78, 71, 65, 58, 51, 45, 39, 32, 26, 20, 12, 0, 0, 0, 0, 0, 0, 118, 110, 103, 93, 86, 80,
		75, 70, 65, 59, 53, 47, 40, 31, 23, 15, 4, 0, 0, 0, 0, 126, 119, 112, 104, 95, 89, 83, 78, 72, 66, 60, 54, 47, 39, 32, 25,
		17, 12, 1, 0, 0, 134, 127, 120, 114, 103, 97, 91, 85, 78, 72, 66, 60, 54, 47, 41, 35, 29, 23, 16, 10, 1, 144, 137, 130,
		124, 113, 107, 101, 95, 88, 82, 76, 70, 64, 57, 51, 45, 39, 33, 26, 15, 1, 152, 145, 138, 132, 123, 117, 111, 105, 98, 92,
		86, 80, 74, 67, 61, 55, 49, 43, 36, 20, 1, 162, 155, 148, 142, 133, 127, 121, 115, 108, 102, 96, 90, 84, 77, 71, 65, 59,
		53, 46, 30, 1, 172, 165, 158, 152, 143, 137, 131, 125, 118, 112, 106, 100, 94, 87, 81, 75, 69, 63, 56, 45, 20, 200, 200,
		200, 200, 200, 200, 200, 200, 198, 193, 188, 183, 178, 173, 168, 163, 158, 153, 148, 129, 104,
	];

	/// <summary>The logarithm of each band's width, in eighths.</summary>
	public static ReadOnlySpan<short> LogWidth =>
	[
		0, 0, 0, 0, 0, 0, 0, 0, 8, 8, 8, 8, 16, 16, 16, 21, 21, 24, 29, 34, 36,
	];

	/// <summary>Where in <see cref="PulseBits"/> a band of a frame length starts.</summary>
	public static ReadOnlySpan<short> PulseIndex =>
	[
		-1, -1, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 41, 41, 41, 82, 82, 123, 164, 200, 222, 0, 0, 0, 0, 0, 0, 0, 0, 41, 41, 41, 41,
		123, 123, 123, 164, 164, 240, 266, 283, 295, 41, 41, 41, 41, 41, 41, 41, 41, 123, 123, 123, 123, 240, 240, 240, 266, 266,
		305, 318, 328, 336, 123, 123, 123, 123, 123, 123, 123, 123, 240, 240, 240, 240, 305, 305, 305, 318, 318, 343, 351, 358,
		364, 240, 240, 240, 240, 240, 240, 240, 240, 305, 305, 305, 305, 343, 343, 343, 351, 351, 370, 376, 382, 387,
	];

	/// <summary>How many there are, then the bits each number of pulses takes, less one.</summary>
	public static ReadOnlySpan<byte> PulseBits =>
	[
		40, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
		40, 15, 23, 28, 31, 34, 36, 38, 39, 41, 42, 43, 44, 45, 46, 47, 47, 49, 50, 51, 52, 53, 54, 55, 55, 57, 58, 59, 60, 61, 62,
		63, 63, 65, 66, 67, 68, 69, 70, 71, 71, 40, 20, 33, 41, 48, 53, 57, 61, 64, 66, 69, 71, 73, 75, 76, 78, 80, 82, 85, 87, 89,
		91, 92, 94, 96, 98, 101, 103, 105, 107, 108, 110, 112, 114, 117, 119, 121, 123, 124, 126, 128, 40, 23, 39, 51, 60, 67, 73,
		79, 83, 87, 91, 94, 97, 100, 102, 105, 107, 111, 115, 118, 121, 124, 126, 129, 131, 135, 139, 142, 145, 148, 150, 153, 155,
		159, 163, 166, 169, 172, 174, 177, 179, 35, 28, 49, 65, 78, 89, 99, 107, 114, 120, 126, 132, 136, 141, 145, 149, 153, 159,
		165, 171, 176, 180, 185, 189, 192, 199, 205, 211, 216, 220, 225, 229, 232, 239, 245, 251, 21, 33, 58, 79, 97, 112, 125,
		137, 148, 157, 166, 174, 182, 189, 195, 201, 207, 217, 227, 235, 243, 251, 17, 35, 63, 86, 106, 123, 139, 152, 165, 177,
		187, 197, 206, 214, 222, 230, 237, 250, 25, 31, 55, 75, 91, 105, 117, 128, 138, 146, 154, 161, 168, 174, 180, 185, 190,
		200, 208, 215, 222, 229, 235, 240, 245, 255, 16, 36, 65, 89, 110, 128, 144, 159, 173, 185, 196, 207, 217, 226, 234, 242,
		250, 11, 41, 74, 103, 128, 151, 172, 191, 209, 225, 241, 255, 9, 43, 79, 110, 138, 163, 186, 207, 227, 246, 12, 39, 71, 99,
		123, 144, 164, 182, 198, 214, 228, 241, 253, 9, 44, 81, 113, 142, 168, 192, 214, 235, 255, 7, 49, 90, 127, 160, 191, 220,
		247, 6, 51, 95, 134, 170, 203, 234, 7, 47, 87, 123, 155, 184, 212, 237, 6, 52, 97, 137, 174, 208, 240, 5, 57, 106, 151,
		192, 231, 5, 59, 111, 158, 202, 243, 5, 55, 103, 147, 187, 224, 5, 60, 113, 161, 206, 248, 4, 65, 122, 175, 224, 4, 67,
		127, 182, 234,
	];

	/// <summary>The most bits that are any use to each band.</summary>
	public static ReadOnlySpan<byte> Caps =>
	[
		224, 224, 224, 224, 224, 224, 224, 224, 160, 160, 160, 160, 185, 185, 185, 178, 178, 168, 134, 61, 37, 224, 224, 224, 224,
		224, 224, 224, 224, 240, 240, 240, 240, 207, 207, 207, 198, 198, 183, 144, 66, 40, 160, 160, 160, 160, 160, 160, 160, 160,
		185, 185, 185, 185, 193, 193, 193, 183, 183, 172, 138, 64, 38, 240, 240, 240, 240, 240, 240, 240, 240, 207, 207, 207, 207,
		204, 204, 204, 193, 193, 180, 143, 66, 40, 185, 185, 185, 185, 185, 185, 185, 185, 193, 193, 193, 193, 193, 193, 193, 183,
		183, 172, 138, 65, 39, 207, 207, 207, 207, 207, 207, 207, 207, 204, 204, 204, 204, 201, 201, 201, 188, 188, 176, 141, 66,
		40, 193, 193, 193, 193, 193, 193, 193, 193, 193, 193, 193, 193, 194, 194, 194, 184, 184, 173, 139, 65, 39, 204, 204, 204,
		204, 204, 204, 204, 204, 201, 201, 201, 201, 198, 198, 198, 187, 187, 175, 140, 66, 40,
	];

	/// <summary>How likely each band's energy is to be as predicted, and how fast that falls off.</summary>
	public static ReadOnlySpan<byte> EnergyModel =>
	[
		72, 127, 65, 129, 66, 128, 65, 128, 64, 128, 62, 128, 64, 128, 64, 128, 92, 78, 92, 79, 92, 78, 90, 79, 116, 41, 115, 40,
		114, 40, 132, 26, 132, 26, 145, 17, 161, 12, 176, 10, 177, 11, 24, 179, 48, 138, 54, 135, 54, 132, 53, 134, 56, 133, 55,
		132, 55, 132, 61, 114, 70, 96, 74, 88, 75, 88, 87, 74, 89, 66, 91, 67, 100, 59, 108, 50, 120, 40, 122, 37, 97, 43, 78, 50,
		83, 78, 84, 81, 88, 75, 86, 74, 87, 71, 90, 73, 93, 74, 93, 74, 109, 40, 114, 36, 117, 34, 117, 34, 143, 17, 145, 18, 146,
		19, 162, 12, 165, 10, 178, 7, 189, 6, 190, 8, 177, 9, 23, 178, 54, 115, 63, 102, 66, 98, 69, 99, 74, 89, 71, 91, 73, 91,
		78, 89, 86, 80, 92, 66, 93, 64, 102, 59, 103, 60, 104, 60, 117, 52, 123, 44, 138, 35, 133, 31, 97, 38, 77, 45, 61, 90, 93,
		60, 105, 42, 107, 41, 110, 45, 116, 38, 113, 38, 112, 38, 124, 26, 132, 27, 136, 19, 140, 20, 155, 14, 159, 16, 158, 18,
		170, 13, 177, 10, 187, 8, 192, 6, 175, 9, 159, 10, 21, 178, 59, 110, 71, 86, 75, 85, 84, 83, 91, 66, 88, 73, 87, 72, 92,
		75, 98, 72, 105, 58, 107, 54, 115, 52, 114, 55, 112, 56, 129, 51, 132, 40, 150, 33, 140, 29, 98, 35, 77, 42, 42, 121, 96,
		66, 108, 43, 111, 40, 117, 44, 123, 32, 120, 36, 119, 33, 127, 33, 134, 34, 139, 21, 147, 23, 152, 20, 158, 25, 154, 26,
		166, 21, 173, 16, 184, 13, 184, 10, 150, 13, 139, 15, 22, 178, 63, 114, 74, 82, 84, 83, 92, 82, 103, 62, 96, 72, 96, 67,
		101, 73, 107, 72, 113, 55, 118, 52, 125, 52, 118, 52, 117, 55, 135, 49, 137, 39, 157, 32, 145, 29, 97, 33, 77, 40,
	];

	/// <summary>Bands' usual energy, in sixteenths.</summary>
	public static ReadOnlySpan<byte> MeanEnergy =>
	[
		103, 100, 92, 85, 81, 77, 72, 70, 78, 75, 73, 71, 78, 74, 69, 72, 70, 74, 76, 71, 60, 60, 60, 60, 60,
	];

	public static ReadOnlySpan<byte> SmallEnergy => [2, 1, 0];

	public static ReadOnlySpan<byte> TapsetTable => [2, 1, 0];

	public static ReadOnlySpan<byte> SpreadTable => [25, 23, 2, 0];

	public static ReadOnlySpan<byte> TrimTable => [126, 124, 119, 109, 87, 41, 19, 9, 4, 2, 0];

	/// <summary>How much energy is predicted from the last frame, by frame length.</summary>
	public static ReadOnlySpan<float> EnergyFromLast => [29440 / 32768f, 26112 / 32768f, 21248 / 32768f, 16384 / 32768f];

	/// <summary>How much energy is predicted from the band below, by frame length.</summary>
	public static ReadOnlySpan<float> EnergyFromBelow => [30147 / 32768f, 22282 / 32768f, 12124 / 32768f, 6554 / 32768f];

	public const float EnergyFromBelowAlone = 4915 / 32768f;

	/// <summary>How time and frequency resolution change, by frame length, whether it's transient, the choice for the frame and the band's.</summary>
	static ReadOnlySpan<sbyte> ResolutionTable =>
	[
		0, -1, 0, -1, 0, -1, 0, -1,
		0, -1, 0, -2, 1, 0, 1, -1,
		0, -2, 0, -3, 2, 0, 1, -1,
		0, -2, 0, -3, 3, 0, 1, -1,
	];

	public static int Resolution( int size, bool transient, int select, int flag ) =>
		ResolutionTable[size * 8 + (transient ? 4 : 0) + select * 2 + flag];

	/// <summary>How the pitch filter's gain is spread over neighbouring samples.</summary>
	public static ReadOnlySpan<float> CombGains =>
	[
		0.3066406250f, 0.2170410156f, 0.1296386719f,
		0.4638671875f, 0.2680664062f, 0f,
		0.7998046875f, 0.1000976562f, 0f,
	];

	/// <summary>The fade between frames. Its square and its reverse's add up to one.</summary>
	public static readonly float[] Window = CreateWindow();

	static float[] CreateWindow()
	{
		var window = new float[Overlap];
		for ( var i = 0; i < Overlap; i++ )
		{
			var sine = Math.Sin( .5 * Math.PI * (i + .5) / Overlap );
			window[i] = (float)Math.Sin( .5 * Math.PI * sine * sine );
		}
		return window;
	}

	/// <summary>The most bits each band can use, in eighths.</summary>
	public static void GetCaps( Span<int> caps, int size, int channels )
	{
		for ( var i = 0; i < Bands; i++ )
		{
			var width = Edges[i + 1] - Edges[i] << size;
			caps[i] = (Caps[Bands * (2 * size + channels - 1) + i] + 64) * channels * width >> 2;
		}
	}

	/// <summary>
	/// Adds what was heard a pitch period ago to a sound, or takes it away with negative gains, changing from one period and
	/// gain to another over the overlap. With one buffer the sound is filtered by its own result.
	/// </summary>
	public static void Comb( float[] output, int outputAt, float[] input, int inputAt, int oldPeriod, int period, int count,
		float oldGain, float gain, int oldTapset, int tapset )
	{
		if ( oldGain == 0 && gain == 0 )
		{
			if ( output != input || outputAt != inputAt ) Array.Copy( input, inputAt, output, outputAt, count );
			return;
		}

		oldPeriod = Math.Max( oldPeriod, 15 );
		period = Math.Max( period, 15 );
		var old0 = oldGain * CombGains[oldTapset * 3];
		var old1 = oldGain * CombGains[oldTapset * 3 + 1];
		var old2 = oldGain * CombGains[oldTapset * 3 + 2];
		var new0 = gain * CombGains[tapset * 3];
		var new1 = gain * CombGains[tapset * 3 + 1];
		var new2 = gain * CombGains[tapset * 3 + 2];

		var i = 0;
		if ( oldGain != gain || oldPeriod != period || oldTapset != tapset )
		{
			for ( ; i < Overlap; i++ )
			{
				var at = inputAt + i;
				var fade = Window[i] * Window[i];
				var was = at - oldPeriod;
				var now = at - period;
				output[outputAt + i] = input[at]
					+ (1 - fade) * (old0 * input[was] + old1 * (input[was + 1] + input[was - 1]) + old2 * (input[was + 2] + input[was - 2]))
					+ fade * (new0 * input[now] + new1 * (input[now + 1] + input[now - 1]) + new2 * (input[now + 2] + input[now - 2]));
			}
		}
		if ( gain == 0 )
		{
			if ( output != input || outputAt != inputAt ) Array.Copy( input, inputAt + i, output, outputAt + i, count - i );
			return;
		}
		for ( ; i < count; i++ )
		{
			var now = inputAt + i - period;
			output[outputAt + i] = input[inputAt + i] + new0 * input[now] + new1 * (input[now + 1] + input[now - 1]) + new2 * (input[now + 2] + input[now - 2]);
		}
	}
}
