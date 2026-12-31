namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// The transform between samples and a spectrum of <paramref name="size"/> coefficients, which fades into its neighbours
/// over <see cref="CeltMode.Overlap"/> samples.
/// </summary>
sealed class Mdct( int size )
{
	const int Overlap = CeltMode.Overlap;
	const int Half = Overlap / 2;

	readonly CosineTransform transform = new( size );
	readonly float[] folded = new float[size];

	/// <summary>
	/// Transforms <c>size + Overlap</c> samples. Coefficients go <paramref name="stride"/> apart, to put several short
	/// transforms' together.
	/// </summary>
	public void Forward( ReadOnlySpan<float> samples, Span<float> spectrum, int stride )
	{
		var half = size / 2;
		var window = CeltMode.Window;

		// Samples outside the middle fold back into it: the end's into the first half, the start's into the second
		for ( var i = 0; i < half; i++ ) folded[i] = -samples[Half + size - 1 - i];
		for ( var i = 0; i < half; i++ ) folded[half + i] = -samples[Half + half - 1 - i];
		for ( var i = 0; i < Half; i++ )
		{
			folded[i] = -samples[Half + size - 1 - i] * window[Half + i] - samples[Half + size + i] * window[Half - 1 - i];
			folded[size - 1 - i] = samples[Half - 1 - i] * window[Half - 1 - i] - samples[Half + i] * window[Half + i];
		}
		transform.Run( folded, 2f / size );
		for ( var i = 0; i < size; i++ ) spectrum[i * stride] = folded[i];
	}

	/// <summary>
	/// Transforms back to <c>size + Overlap</c> samples. The first <see cref="CeltMode.Overlap"/> add to what the transform
	/// before left there, and the last are for the one after to add to.
	/// </summary>
	public void Inverse( ReadOnlySpan<float> spectrum, int stride, Span<float> samples )
	{
		var half = size / 2;
		var window = CeltMode.Window;
		for ( var i = 0; i < size; i++ ) folded[i] = spectrum[i * stride];
		transform.Run( folded, 1 );

		// Undo the folding: half of the result is the first half backwards, the other the second half backwards
		for ( var i = 0; i < Half; i++ )
		{
			var early = folded[size - 1 - i];
			samples[Half - 1 - i] += early * window[Half - 1 - i];
			samples[Half + i] = samples[Half + i] - early * window[Half + i];
			var late = -folded[i];
			samples[Half + size - 1 - i] = late * window[Half + i];
			samples[Half + size + i] = late * window[Half - 1 - i];
		}
		for ( var i = Half; i < half; i++ )
		{
			samples[Half + i] = -folded[size - 1 - i];
			samples[Half + size - 1 - i] = -folded[i];
		}
	}
}
