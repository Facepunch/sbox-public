using System.Runtime.CompilerServices;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>Reads material feature rules while compiling shader source.</summary>
public static partial class FeatureRuleCompiler
{
	/// <summary>The rules in a text of FEATURES lines, in order (lines that aren't rules are skipped).</summary>
	public static FeatureRules Parse( string text )
	{
		var rules = new List<FeatureRules.Rule>();
		foreach ( Match m in RuleLine().Matches( text ) )
		{
			var kind = m.Groups["kind"].Value;
			var count = m.Groups["count"].Success ? int.Parse( m.Groups["count"].Value, CultureInfo.InvariantCulture ) : 1;
			var arguments = new List<(string, int)>();
			foreach ( var argument in m.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) )
			{
				var equals = argument.IndexOf( "==", StringComparison.Ordinal );
				arguments.Add( equals < 0 ? (argument, -1) : (argument[..equals].Trim(), int.Parse( argument[(equals + 2)..].Trim(), CultureInfo.InvariantCulture )) );
			}

			if ( arguments.Count > 0 ) rules.Add( new FeatureRules.Rule( kind, count, arguments, m.Value.Trim() ) );
		}

		return rules.Count == 0 ? FeatureRules.None : new FeatureRules( rules );
	}

	static readonly ConditionalWeakTable<PassModule, Dictionary<int, FeatureRules>> read = new();

	/// <summary>
	/// The rules of <paramref name="module"/>'s <c>MATERIAL_INPUTS</c> block, read with <see cref="FeatureRules.ShaderDefine"/> set to
	/// <paramref name="shader"/> (which of the shaders it stands in for), once per module. None when it declares none.
	/// </summary>
	public static FeatureRules Read( PassModule module, int shader = 0 )
	{
		var known = read.GetValue( module, _ => new Dictionary<int, FeatureRules>() );
		lock ( known )
		{
			if ( known.TryGetValue( shader, out var rules ) ) return rules;
		}

		var values = new Dictionary<string, int>( StringComparer.Ordinal ) { ["MATERIAL_INPUTS"] = 1, [FeatureRules.ShaderDefine] = shader };
		var surface = MaterialInputs.IsSurface( module );

		var lines = module.Kept( values, "feature rules", () =>
		{
			var text = new System.Text.StringBuilder();
			foreach ( var stage in surface ? [StageKind.Pixel] : new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				if ( !surface && !module.Has( stage ) ) continue;
				foreach ( Match m in RuleLine().Matches( MaterialInputs.Code( module.CompiledLines( stage, values ) ) ) ) text.Append( m.Value ).Append( '\n' );
			}

			return text.ToString();
		}, static t => t, static t => t );

		// A rule an include gives every stage counts once
		var parsed = Parse( lines );
		if ( !surface && !parsed.IsEmpty ) parsed = new FeatureRules( parsed.Rules.DistinctBy( r => r.Text ).ToArray() );
		lock ( known ) known[shader] = parsed;
		return parsed;
	}

	[GeneratedRegex( @"\bFeatureRule\s*\(\s*(?<kind>Allow|Requires|ChildOf)(?<count>\d+)?\s*\((?<args>[^()]*)\)" )]
	private static partial Regex RuleLine();
}
