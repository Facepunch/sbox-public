using System.Globalization;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// What a material of a shader offers its editor in one feature state, as typed records: the shader's features and their
/// rules, the properties the state shows (input textures and parameters), its literal attributes and the input faces are
/// mapped by. Read from <see cref="MaterialInputs"/>. <see cref="MaterialEditorDescription"/> writes it as the text the
/// native material editor reads, so the snapshots that text is checked against check this too.
/// </summary>
public sealed partial class MaterialSchema
{
	/// <summary>
	/// A feature (<c>Feature( F_DETAIL_TEXTURE, 0..2 ( 0 = "None", 1 = "Mod2X", 2 = "Overlay" ), "Detail Texture" )</c>):
	/// its range, group and value names. A hidden one (<c>FeatureUpgrade</c>) isn't shown, and new materials take
	/// <see cref="NewDefault"/> (-1 for none).
	/// </summary>
	public sealed record Feature( string Name, int Min, int Max, string Group, IReadOnlyList<string> ValueNames, bool Hidden, int NewDefault );

	/// <summary>What a <see cref="Rule"/> asks of its features.</summary>
	public enum RuleKind
	{
		/// <summary>At most <see cref="Rule.Count"/> of them on.</summary>
		Allow,
		/// <summary>The first needs <see cref="Rule.Count"/> of the others on.</summary>
		Requires,
		/// <summary>The first is only offered under the others.</summary>
		ChildOf,
	}

	/// <summary>
	/// A feature rule (<c>FeatureRule( Allow1( F_ALPHA_TEST, F_TRANSLUCENT ), "Not compatible" )</c>): its features, each with
	/// the value it's about (-1 for any value but 0), and the message shown when it disables one.
	/// </summary>
	public sealed record Rule( RuleKind Kind, int Count, IReadOnlyList<(string Feature, int Value)> Features, string Message );

	/// <summary>What a <see cref="Property"/> holds.</summary>
	public enum PropertyKind
	{
		/// <summary><c>float</c> to <c>float4</c>.</summary>
		Float,
		/// <summary><c>int</c> to <c>int4</c>, or <c>uint</c>.</summary>
		Int,
		/// <summary><c>bool</c>.</summary>
		Bool,
		/// <summary>An input texture: a file, or a constant colour.</summary>
		Texture,
	}

	/// <summary>
	/// Where a property is listed (<c>UiGroup( "Color,10/Tint,5/20" )</c>): a heading, an optional subgroup, and the orders
	/// they and the property sort by (null where not given). <see cref="Text"/> is the annotation as written.
	/// </summary>
	public readonly record struct UiGroup( string Heading, int? HeadingOrder, string Subgroup, int? SubgroupOrder, int? Order, string Text )
	{
		/// <summary>
		/// A <c>UiGroup</c> annotation's text: up to three parts by <c>/</c>, the heading, then the subgroup, each with
		/// <c>,order</c>; a last part that is only a number is the property's order.
		/// </summary>
		public static UiGroup Parse( string text )
		{
			text ??= "";
			var parts = text.Split( '/' );
			var count = parts.Length;
			int? order = null;
			if ( count > 1 && int.TryParse( parts[^1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var last ) )
			{
				order = last;
				count--;
			}

			var (heading, headingOrder) = Named( parts[0] );
			var (subgroup, subgroupOrder) = count > 1 ? Named( parts[1] ) : ("", null);
			return new UiGroup( heading, headingOrder, subgroup, subgroupOrder, order, text );
		}

		static (string Name, int? Order) Named( string part )
		{
			var comma = part.LastIndexOf( ',' );
			if ( comma >= 0 && int.TryParse( part[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var order ) )
				return (part[..comma].Trim(), order);
			return (part.Trim(), null);
		}
	}

	/// <summary>
	/// How an input texture is read from its file: dimension (<c>2D</c>, <c>CUBE</c>, <c>3D</c>), the file ending its name is
	/// found by (<c>color</c> for <c>rock_color.png</c>), the file used when none is given, colour space, the fewest bits a
	/// channel keeps and the image processor applied.
	/// </summary>
	public sealed record TextureInput( string Dimension, string FileEnding, string DefaultFile, bool Srgb, int MinBits, string Processor );

	/// <summary>
	/// One thing a material sets: a parameter (<c>g_flMetalness</c>) or an input texture (<c>TextureColor</c>), by the name
	/// the <c>.vmat</c> stores it under. <see cref="Type"/> is the shader's type (<c>float3</c>, <c>sampler2D</c>), <see cref="Ui"/>
	/// the control it asks for (<c>Slider</c>, <c>Color</c>, <c>VectorText</c>, <c>CheckBox</c>, <c>Texture</c>). Defaults,
	/// minimums and maximums are four components; <see cref="Min"/> and <see cref="Max"/> are null when unbounded.
	/// <see cref="Texture"/> is set for input textures only.
	/// </summary>
	public sealed record Property( string Name, PropertyKind Kind, string Type, int Components, string Ui, UiGroup Group, float Step,
		float[] Default, float[] Min, float[] Max, TextureInput Texture );

	/// <summary>
	/// An attribute the material records (<c>BoolAttribute( overlay, true )</c> as 1): kind (<c>Bool</c>, <c>Float</c>,
	/// <c>Float3</c>, <c>Texture</c>) and value. <see cref="IsExpression"/> when the features decide it, evaluated for this state.
	/// </summary>
	public sealed record Attribute( string Name, string Kind, float[] Value, bool IsExpression );

	/// <summary>The FEATURES lines the features and rules were read from.</summary>
	public string FeatureLines { get; init; } = "";

	/// <summary>The features, in the order declared.</summary>
	public IReadOnlyList<Feature> Features { get; init; } = [];

	/// <summary>The rules over them, in the order declared.</summary>
	public IReadOnlyList<Rule> Rules { get; init; } = [];

	/// <summary>The properties this state shows, by name; input textures and parameters never share one.</summary>
	public IReadOnlyList<Property> Properties { get; init; } = [];

	/// <summary>The attributes with a value in this state.</summary>
	public IReadOnlyList<Attribute> Attributes { get; init; } = [];

	/// <summary>The input texture whose size a face's uvs are mapped by (<c>TextureColor</c>), or null.</summary>
	public string RepresentativeInput { get; init; }

	/// <summary>A property by name, or null.</summary>
	public Property Find( string name ) => Properties.FirstOrDefault( p => p.Name == name );

	/// <summary>A feature by name (case-insensitive, as rules name them), or null.</summary>
	public Feature FindFeature( string name ) => Features.FirstOrDefault( f => string.Equals( f.Name, name, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// What <paramref name="module"/> offers a material with these feature values (a feature it doesn't set is its lowest
	/// value). Each feature state can show other properties, so read again when one changes.
	/// </summary>
	public static MaterialSchema Read( PassModule module, IReadOnlyDictionary<string, int> features )
	{
		var inputs = MaterialInputs.Read( module, features );
		var (declared, rules) = ReadFeatures( inputs.FeatureLines );
		var properties = new SortedDictionary<string, Property>( StringComparer.Ordinal );

		// The inputs of each texture shown, then the parameters; a name is listed once, by what first claims it
		foreach ( var texture in inputs.ShownTextures )
		{
			foreach ( var name in texture.Channels.SelectMany( c => c.Inputs ) )
			{
				if ( !inputs.Inputs.TryGetValue( name, out var input ) || properties.ContainsKey( name ) ) continue;
				properties[name] = InputProperty( input );
			}
		}

		foreach ( var parameter in inputs.Parameters )
		{
			if ( properties.ContainsKey( parameter.Name ) ) continue;
			properties[parameter.Name] = ParameterProperty( parameter );
		}

		// The representative texture's first input
		string representative = null;
		if ( inputs.RepresentativeTexture is { } texture2 && inputs.Declared.FirstOrDefault( t => t.Name == texture2 ) is { Channels: [{ Inputs: [var first, ..] }, ..] } )
			representative = first;

		return new MaterialSchema
		{
			FeatureLines = inputs.FeatureLines,
			Features = declared,
			Rules = rules,
			Properties = [.. properties.Values],
			Attributes = [.. inputs.Attributes.Select( a => new Attribute( a.Name, a.Kind, a.Value, inputs.ExpressionAttributes.Contains( a.Name ) ) )],
			RepresentativeInput = representative,
			Packs = [.. inputs.ShownTextures.Select( t => new Pack( t.Name, t.Type, t.Format, [.. t.Channels.Select( c => new PackChannel( c.Channels, c.Inputs, c.Algorithm, c.Srgb ) )] ) )],
		};
	}

	static Property InputProperty( MaterialInputs.Input input )
	{
		var type = input.Type switch { "CUBE" => "samplerCUBE", "3D" => "sampler3D", _ => "sampler2D" };
		return new Property( input.Name, PropertyKind.Texture, type, 4, "Texture", UiGroup.Parse( input.Group ), 0, Pad( input.Default ), null, null,
			new TextureInput( input.Type, input.FileEnding, input.DefaultFile ?? "", input.Srgb, input.MinBits, input.Processor ) );
	}

	static Property ParameterProperty( MaterialInputs.Parameter parameter )
	{
		var a = parameter.Annotations;
		var count = parameter.Type.Length > 0 && char.IsDigit( parameter.Type[^1] ) ? parameter.Type[^1] - '0' : 1;
		var kind = parameter.Type.StartsWith( "float", StringComparison.Ordinal ) ? PropertyKind.Float
			: parameter.Type.StartsWith( "bool", StringComparison.Ordinal ) ? PropertyKind.Bool : PropertyKind.Int;

		// A range sets its components over 0 and 1; without one a parameter is unbounded
		float[] min = null, max = null;
		if ( Numbers( a, "Range", count * 2 ) is { } range )
		{
			min = [0, 0, 0, 0];
			max = [1, 1, 1, 1];
			for ( int i = 0; i < count && i < 4; i++ )
			{
				min[i] = range[i];
				max[i] = range[count + i];
			}
		}

		var ui = UiTypeAnnotation().Match( a ) is { Success: true } u ? u.Groups["type"].Value : DefaultUi( parameter.Type );
		var step = UiStepAnnotation().Match( a ) is { Success: true } s && float.TryParse( s.Groups["step"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var stepValue ) ? stepValue : 0;
		var group = UiGroupAnnotation().Match( a ) is { Success: true } g ? g.Groups["group"].Value : "";
		return new Property( parameter.Name, kind, parameter.Type, count, ui, UiGroup.Parse( group ), step, Pad( Numbers( a, "Default", count ) ), min, max, null );
	}

	/// <summary>
	/// The features and rules of a text of FEATURES lines, as vfx read a <c>.shader</c>'s FEATURES block: a feature per
	/// <c>Feature( F_X, 0..N ... )</c> (the first of a name, ignoring case), hidden by a <c>FeatureUpgrade</c> that names it,
	/// then a rule per <c>FeatureRule</c>, naming only declared features.
	/// </summary>
	public static (IReadOnlyList<Feature> Features, IReadOnlyList<Rule> Rules) ReadFeatures( string featureLines )
	{
		var features = new List<Feature>();
		foreach ( var statement in Statements( featureLines ?? "" ) )
		{
			if ( FeatureUpgradeLine().Match( statement ) is { Success: true } upgrade )
			{
				var at = features.FindIndex( f => string.Equals( f.Name, upgrade.Groups["name"].Value, StringComparison.OrdinalIgnoreCase ) );
				if ( at < 0 ) continue;
				features[at] = features[at] with { Hidden = true, NewDefault = int.Parse( upgrade.Groups["value"].Value, CultureInfo.InvariantCulture ) };
			}
			else if ( FeatureLine().Match( statement ) is { Success: true } declared && features.TrueForAll( f => !string.Equals( f.Name, declared.Groups["name"].Value, StringComparison.OrdinalIgnoreCase ) ) )
			{
				features.Add( ReadFeature( declared ) );
			}
		}

		var rules = new List<Rule>();
		foreach ( var statement in Statements( featureLines ?? "" ) )
		{
			if ( RuleLine().Match( statement ) is not { Success: true } rule ) continue;
			var named = new List<(string, int)>();
			foreach ( var argument in rule.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) )
			{
				var equals = argument.IndexOf( "==", StringComparison.Ordinal );
				var name = equals < 0 ? argument : argument[..equals].Trim();
				var feature = features.Find( f => string.Equals( f.Name, name, StringComparison.OrdinalIgnoreCase ) );
				if ( feature is null ) continue;
				named.Add( (feature.Name, equals < 0 ? -1 : int.Parse( argument[(equals + 2)..].Trim(), CultureInfo.InvariantCulture )) );
			}

			var kind = Enum.Parse<RuleKind>( rule.Groups["kind"].Value );
			var count = rule.Groups["count"].Success ? int.Parse( rule.Groups["count"].Value, CultureInfo.InvariantCulture ) : 1;
			rules.Add( new Rule( kind, count, named, rule.Groups["message"].Value ) );
		}

		return (features, rules);
	}

	/// <summary>A <c>Feature( F_X, 0..N ( 0 = "A", 1 = "B" ), "Group" )</c> declaration.</summary>
	static Feature ReadFeature( Match declared )
	{
		var names = new List<string>();
		var group = "";

		// Value names in brackets straight after the range (vfx forgives a missing closing bracket), then the group: the first
		// quoted text that isn't a value's name
		var rest = declared.Groups["rest"].Value;
		var named = new HashSet<int>();
		var trimmed = rest.TrimStart();
		if ( trimmed.StartsWith( '(' ) )
		{
			foreach ( Match value in ValueName().Matches( trimmed ) )
			{
				names.Add( value.Groups["text"].Value );
				named.Add( rest.Length - trimmed.Length + value.Groups["text"].Index - 1 );
			}
		}

		foreach ( Match quoted in Quoted().Matches( rest ) )
		{
			if ( named.Contains( quoted.Index ) ) continue;
			group = quoted.Groups["text"].Value;
			break;
		}

		return new Feature( declared.Groups["name"].Value, int.Parse( declared.Groups["min"].Value, CultureInfo.InvariantCulture ),
			int.Parse( declared.Groups["max"].Value, CultureInfo.InvariantCulture ), group, names, false, -1 );
	}

	/// <summary>The statements of FEATURES lines, comments dropped: each line, or each part of one ended by <c>;</c>.</summary>
	static IEnumerable<string> Statements( string lines )
	{
		foreach ( var raw in lines.Replace( "\r", "" ).Split( '\n' ) )
		{
			var line = raw;
			var comment = CommentStart( line );
			if ( comment >= 0 ) line = line[..comment];
			foreach ( var part in line.Split( ';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) ) yield return part;
		}
	}

	/// <summary>Where a line's <c>//</c> comment starts, outside quoted text; -1 for none.</summary>
	static int CommentStart( string line )
	{
		var quoted = false;
		for ( int i = 0; i + 1 < line.Length; i++ )
		{
			if ( line[i] == '"' ) quoted = !quoted;
			else if ( !quoted && line[i] == '/' && line[i + 1] == '/' ) return i;
		}

		return -1;
	}

	static float[] Pad( float[] values )
	{
		var padded = new float[4];
		if ( values is not null ) Array.Copy( values, padded, Math.Min( 4, values.Length ) );
		return padded;
	}

	/// <summary>An annotation's numbers: <c>Default( 1 )</c>, <c>Default3( 1, 1, 1 )</c>, <c>Range2( 0, 0, 1, 1 )</c>.</summary>
	static float[] Numbers( string annotations, string name, int count )
	{
		var m = Regex.Match( annotations, $@"\b{name}(?<n>[1-4])?\s*\((?<args>[^()]*)\)" );
		if ( !m.Success ) return null;
		var values = m.Groups["args"].Value.Split( ',' ).Select( v => float.TryParse( v.Trim().TrimEnd( 'f' ), NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : 0 ).ToArray();
		return values.Length >= count ? values[..count] : [.. values, .. new float[count - values.Length]];
	}

	/// <summary>A type's default control, as vfx's variable type table gives it.</summary>
	static string DefaultUi( string type ) => type switch
	{
		"float" or "int" or "uint" => "Slider",
		"bool" => "CheckBox",
		_ => "VectorText",
	};

	[GeneratedRegex( @"\bUiType\s*\(\s*(?<type>\w+)\s*\)" )]
	private static partial Regex UiTypeAnnotation();

	[GeneratedRegex( @"\bUiStep\s*\(\s*(?<step>[^)]*)\)" )]
	private static partial Regex UiStepAnnotation();

	[GeneratedRegex( @"\bUiGroup\s*\(\s*""(?<group>[^""]*)""\s*\)" )]
	private static partial Regex UiGroupAnnotation();

	[GeneratedRegex( @"^Feature\s*\(\s*(?<name>F_\w+)\s*,\s*(?<min>\d+)\s*\.\.\s*(?<max>\d+)(?<rest>.*)$" )]
	private static partial Regex FeatureLine();

	[GeneratedRegex( @"^FeatureUpgrade\s*\(\s*(?<name>F_\w+)\s*,\s*(?<value>-?\d+)" )]
	private static partial Regex FeatureUpgradeLine();

	[GeneratedRegex( @"^FeatureRule\s*\(\s*(?<kind>Allow|Requires|ChildOf)(?<count>\d+)?\s*\((?<args>[^()]*)\)\s*(?:,\s*""(?<message>[^""]*)"")?" )]
	private static partial Regex RuleLine();

	[GeneratedRegex( @"\d+\s*=\s*""(?<text>[^""]*)""" )]
	private static partial Regex ValueName();

	[GeneratedRegex( @"""(?<text>[^""]*)""" )]
	private static partial Regex Quoted();
}
