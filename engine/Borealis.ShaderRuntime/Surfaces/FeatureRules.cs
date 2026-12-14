namespace Borealis.Slang;

/// <summary>
/// Apply the feature rules in <c>MATERIAL_INPUTS</c> in declaration order.
/// Stop after a pass makes no changes or after 100 passes.
/// </summary>
public sealed class FeatureRules
{
	/// <summary>
	/// The define a module's block is read with for the rules of one of the shaders a surface stands in for: the shader's
	/// place in the surface's <c>[Source( "Shader: ..." )]</c> list (standard's: 0 complex, 1 simple, 2 generic), 0 by default.
	/// </summary>
	public const string ShaderDefine = "MATERIAL_SHADER";

	/// <summary>One rule: what it does, how many it allows or requires, and its arguments (a feature, and the value it matches, -1 for any but 0).</summary>
	public sealed record Rule( string Kind, int Count, IReadOnlyList<(string Feature, int Value)> Arguments, string Text );

	/// <summary>The rules, in the block's order.</summary>
	public IReadOnlyList<Rule> Rules { get; }

	/// <summary>No rules.</summary>
	public static FeatureRules None { get; } = new( [] );

	/// <summary>Rules already decoded from a compiled shader.</summary>
	public FeatureRules( IReadOnlyList<Rule> rules ) => Rules = rules;

	/// <summary>Whether there are none.</summary>
	public bool IsEmpty => Rules.Count == 0;

	/// <summary>Every feature a rule names.</summary>
	public IEnumerable<string> Features => Rules.SelectMany( r => r.Arguments.Select( a => a.Feature ) ).Distinct( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// <paramref name="values"/> through the rules: a copy holding every feature of the values and of the rules (those it
	/// doesn't set at 0). The values themselves when there are no rules.
	/// </summary>
	public IReadOnlyDictionary<string, int> Apply( IReadOnlyDictionary<string, int> values )
	{
		if ( IsEmpty ) return values;
		var result = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in values ) result[name] = value;
		foreach ( var rule in Rules )
			foreach ( var argument in rule.Arguments ) result.TryAdd( argument.Feature, 0 );
		ApplyInPlace( result );
		return result;
	}

	/// <summary>Apply the rules to <paramref name="values"/> in place (a feature missing from them is 0). Whether anything changed.</summary>
	public bool ApplyInPlace( IDictionary<string, int> values )
	{
		var any = false;
		bool Set( (string Feature, int Value) argument ) => values.TryGetValue( argument.Feature, out var v ) && (argument.Value == -1 ? v != 0 : v == argument.Value);
		void Clear( string feature )
		{
			values[feature] = 0;
			any = true;
		}

		for ( int loop = 0; loop < 100; loop++ )
		{
			var changed = false;
			foreach ( var rule in Rules )
			{
				if ( rule.Kind == "Allow" )
				{
					var found = 0;
					foreach ( var argument in rule.Arguments )
					{
						if ( !Set( argument ) ) continue;
						if ( found < rule.Count ) found++;
						else
						{
							Clear( argument.Feature );
							changed = true;
						}
					}
				}
				else if ( Set( rule.Arguments[0] ) )
				{
					var found = 0;
					for ( int i = 1; i < rule.Arguments.Count; i++ )
						if ( Set( rule.Arguments[i] ) ) found++;

					// Requires and ChildOf: the first only with enough of the rest
					if ( found < rule.Count )
					{
						Clear( rule.Arguments[0].Feature );
						changed = true;
					}
				}
			}

			if ( !changed ) break;
		}

		return any;
	}

}
