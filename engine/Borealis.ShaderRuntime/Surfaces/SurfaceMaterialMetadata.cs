namespace Borealis.Slang;

/// <summary>Source-independent material rules and boolean attribute tables.</summary>
public sealed class SurfaceMaterialMetadata
{
	/// <summary>Feature rules by the material's source shader index.</summary>
	public FeatureRules[] Rules { get; init; } = [];

	/// <summary>Features that affect boolean attributes, in mixed-radix table order.</summary>
	public string[] Features { get; init; } = [];

	/// <summary>Lowest value of each attribute feature.</summary>
	public int[] Minimum { get; init; } = [];

	/// <summary>Highest value of each attribute feature.</summary>
	public int[] Maximum { get; init; } = [];

	/// <summary>Boolean attributes for each combination; the last feature changes fastest.</summary>
	public IReadOnlyDictionary<string, bool>[] Attributes { get; init; } = [];

	/// <summary>Already compiled attributes for a material's feature values.</summary>
	public IReadOnlyDictionary<string, bool> ResolveAttributes( IReadOnlyDictionary<string, int> values )
	{
		values ??= new Dictionary<string, int>();
		if ( Rules.Length > 0 ) values = Rules[0].Apply( values );
		var index = 0;
		for ( var i = 0; i < Features.Length; i++ )
		{
			var value = values.TryGetValue( Features[i], out var supplied ) ? supplied : 0;
			index = checked(index * (Maximum[i] - Minimum[i] + 1) + Math.Clamp( value, Minimum[i], Maximum[i] ) - Minimum[i]);
		}
		return Attributes[index];
	}
}
