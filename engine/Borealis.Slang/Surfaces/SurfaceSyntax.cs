using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>An attribute as written in a module: its name, its arguments' text and where it starts.</summary>
public sealed record WrittenAttribute( string Name, IReadOnlyList<string> Arguments, int Index )
{
	/// <summary>Argument <paramref name="index"/>'s text, or null.</summary>
	public string this[int index] => index < Arguments.Count ? Arguments[index] : null;
}

/// <summary>A bracketed attribute list as written: where its <c>[</c> and <c>]</c> are, and its attributes.</summary>
public sealed record WrittenAttributeList( int Open, int Close, IReadOnlyList<WrittenAttribute> Attributes );

/// <summary>
/// A declaration at one depth of a module or a struct body, with the attribute lists before it: a field (a declaration
/// ending in <c>;</c>), or one with a body (a method, a struct).
/// </summary>
public sealed record WrittenMember( int Start, int End, bool HasBody, IReadOnlyList<WrittenAttributeList> Lists )
{
	/// <summary>Every attribute in its lists, in order.</summary>
	public IEnumerable<WrittenAttribute> Attributes => Lists.SelectMany( l => l.Attributes );

	/// <summary>A field's name and type (as the declaration's text has them), or null for anything else.</summary>
	public (string Type, string Name, int TypeIndex, int TypeLength, bool Public, int DeclarationIndex)? Field { get; init; }

	/// <summary>A method's name, or null.</summary>
	public string Method { get; init; }

	/// <summary>A field's initializer (<c>float3 Tint = float3( 1, 1, 1 );</c>): its default; null without one.</summary>
	public WrittenInitializer Initializer { get; init; }
}

/// <summary>A field's initializer as written: the expression's text and where it starts.</summary>
public sealed record WrittenInitializer( string Text, int Index );

/// <summary>
/// Reads the declarations a surface module makes in attribute syntax, independent of Slang: attribute lists in any order,
/// over lines, with strings, enum members (<c>BlendMode.Alpha</c>), numbers and field names as arguments. The same reader
/// serves the editor, offline and run-time compiles, so they agree on what the author wrote.
/// </summary>
public static partial class SurfaceSyntax
{
	/// <summary>The members at the depth of <c>[start, end)</c> of <paramref name="bare"/> (the text masked: <see cref="ShaderDeclaration.Masked"/>).</summary>
	internal static List<WrittenMember> Members( string text, string bare, int start, int end )
	{
		var members = new List<WrittenMember>();
		var lists = new List<WrittenAttributeList>();
		var i = start;
		while ( i < end )
		{
			var c = bare[i];
			if ( char.IsWhiteSpace( c ) || c == ';' )
			{
				i++;
				continue;
			}

			if ( c == '#' )
			{
				while ( i < end && bare[i] != '\n' ) i++;
				continue;
			}

			if ( c == '[' )
			{
				var close = Matching( bare, i, '[', ']', end );
				if ( close < 0 ) break;
				lists.Add( new WrittenAttributeList( i, close, List( text, bare, i, close ) ) );
				i = close + 1;
				continue;
			}

			var declaration = i;
			var parentheses = 0;
			var braces = 0;
			var angles = 0;
			var assigned = -1;
			while ( i < end )
			{
				// After an initializer's = (outside parentheses and generic arguments), braces are its initializer list
				var ch = bare[i];
				if ( ch == '(' ) parentheses++;
				else if ( ch == ')' ) parentheses--;
				else if ( assigned < 0 && ch == '<' ) angles++;
				else if ( assigned < 0 && ch == '>' ) angles--;
				else if ( parentheses == 0 && angles == 0 && ch == '=' && assigned < 0 ) assigned = i;
				else if ( assigned >= 0 && ch == '{' ) braces++;
				else if ( assigned >= 0 && ch == '}' ) braces--;
				else if ( parentheses == 0 && braces == 0 && (ch == ';' || ch == '{') ) break;
				i++;
			}

			if ( i >= end ) break;
			if ( bare[i] == '{' )
			{
				var close = Matching( bare, i, '{', '}', end );
				var head = bare[declaration..i];
				var open = head.IndexOf( '(' );
				string method = null;
				if ( open > 0 && MethodName().Match( head[..open] ) is { Success: true } m ) method = m.Groups[1].Value;
				members.Add( new WrittenMember( declaration, close < 0 ? end : close + 1, true, lists ) { Method = method } );
				i = close < 0 ? end : close + 1;
			}
			else
			{
				var decl = bare[declaration..i];
				(string, string, int, int, bool, int)? field = null;
				if ( FieldDeclaration().Match( decl ) is { Success: true } f && !NotAType.Contains( f.Groups["type"].Value ) )
				{
					var mods = f.Groups["mods"].Value;
					field = (f.Groups["type"].Value, f.Groups["name"].Value, declaration + f.Groups["type"].Index, f.Groups["type"].Length, Regex.IsMatch( mods, @"\bpublic\b" ), declaration + f.Groups["type"].Index - mods.Length);
				}

				var initializer = field is not null && assigned >= 0 ? new WrittenInitializer( text[(assigned + 1)..i].Trim(), assigned + 1 ) : null;
				members.Add( new WrittenMember( declaration, i + 1, false, lists ) { Field = field, Initializer = initializer } );
				i++;
			}

			lists = new List<WrittenAttributeList>();
		}

		return members;
	}

	static readonly HashSet<string> NotAType = new( StringComparer.Ordinal ) { "return", "module", "import", "typealias", "typedef", "using", "namespace", "static", "const", "extern", "__exported", "implementing", "__include", "export" };

	[GeneratedRegex( @"^\s*(?<mods>(?:(?:public|private|internal|nointerpolation|linear|centroid|noperspective|precise|uniform|groupshared)\s+)*)(?<type>[A-Za-z_][\w:.]*(?:\s*<[^>;{}]*>)?)\s+(?<name>[A-Za-z_]\w*)\s*(?:\[\s*\w*\s*\])?\s*(?::\s*\w+)?\s*(?:=[^;]*)?\s*$", RegexOptions.Singleline )]
	private static partial Regex FieldDeclaration();

	[GeneratedRegex( @"([A-Za-z_]\w*)\s*(?:<[^()]*>)?\s*$" )]
	private static partial Regex MethodName();

	/// <summary>The index of the bracket closing the one at <paramref name="open"/>, other brackets nested; -1 without one.</summary>
	internal static int Matching( string bare, int open, char opening, char closing, int end )
	{
		var depth = 0;
		for ( int i = open; i < end; i++ )
		{
			if ( bare[i] == opening ) depth++;
			else if ( bare[i] == closing && --depth == 0 ) return i;
		}

		return -1;
	}

	/// <summary>The attributes of the list from <paramref name="open"/> (<c>[</c>) to <paramref name="close"/> (<c>]</c>).</summary>
	internal static List<WrittenAttribute> List( string text, string bare, int open, int close )
	{
		var attributes = new List<WrittenAttribute>();
		foreach ( var (from, to) in Split( bare, open + 1, close ) )
		{
			var at = from;
			while ( at < to && char.IsWhiteSpace( bare[at] ) ) at++;
			if ( at >= to ) continue;
			var name = Name().Match( bare, at, to - at );
			if ( !name.Success || name.Index != at )
			{
				attributes.Add( new WrittenAttribute( text[at..to].Trim(), [], at ) );
				continue;
			}

			var after = name.Index + name.Length;
			while ( after < to && char.IsWhiteSpace( bare[after] ) ) after++;
			var arguments = new List<string>();
			if ( after < to && bare[after] == '(' )
			{
				var end = Matching( bare, after, '(', ')', to );
				if ( end < 0 ) end = to;
				foreach ( var (a, b) in Split( bare, after + 1, end ) )
				{
					var argument = text[a..b].Trim();
					if ( argument.Length > 0 ) arguments.Add( argument );
				}
			}

			attributes.Add( new WrittenAttribute( name.Value, arguments, at ) );
		}

		return attributes;
	}

	[GeneratedRegex( @"[A-Za-z_][\w]*(?:::[A-Za-z_]\w*)*" )]
	private static partial Regex Name();

	/// <summary>The parts of <c>[from, to)</c> between commas outside parentheses and brackets.</summary>
	static IEnumerable<(int From, int To)> Split( string bare, int from, int to )
	{
		var depth = 0;
		var start = from;
		for ( int i = from; i < to; i++ )
		{
			var c = bare[i];
			if ( c is '(' or '[' or '{' ) depth++;
			else if ( c is ')' or ']' or '}' ) depth--;
			else if ( c == ',' && depth == 0 )
			{
				yield return (start, i);
				start = i + 1;
			}
		}

		yield return (start, to);
	}

	/// <summary>An argument as a string literal's contents, or null when it isn't one.</summary>
	public static string String( string argument )
	{
		if ( argument is null || argument.Length < 2 || argument[0] != '"' || argument[^1] != '"' ) return null;
		return argument[1..^1].Replace( "\\\"", "\"", StringComparison.Ordinal ).Replace( "\\\\", "\\", StringComparison.Ordinal );
	}

	/// <summary>An argument as a number, or null when it isn't one.</summary>
	public static float? Number( string argument )
	{
		if ( argument is null ) return null;
		var t = argument.Trim().TrimEnd( 'f', 'F' );
		return float.TryParse( t, NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : null;
	}

	/// <summary>An argument as <c>Type.Member</c> of <paramref name="type"/>: the member, or null when it isn't one.</summary>
	public static string Member( string argument, string type )
	{
		if ( argument is null ) return null;
		var t = argument.Trim();
		return t.StartsWith( type + ".", StringComparison.Ordinal ) && Regex.IsMatch( t[(type.Length + 1)..], @"^[A-Za-z_]\w*$" ) ? t[(type.Length + 1)..] : null;
	}

	/// <summary>A number in the invariant form generated declarations write.</summary>
	public static string Format( float value ) => value.ToString( "R", CultureInfo.InvariantCulture );

	/// <summary>
	/// A value type's scalar (<c>float</c>, <c>int</c>, <c>uint</c>, <c>bool</c>, <c>half</c>) and component count, 1 to 4;
	/// null for any other type.
	/// </summary>
	public static (string Scalar, int Components)? Shape( string type )
	{
		var m = ValueType().Match( type ?? "" );
		return m.Success ? (m.Groups["scalar"].Value, m.Groups["n"].Success ? m.Groups["n"].Value[0] - '0' : 1) : null;
	}

	[GeneratedRegex( @"^(?<scalar>float|int|uint|bool|half)(?<n>[1-4])?$" )]
	private static partial Regex ValueType();

	/// <summary>
	/// The value of a field's initializer for a field of <paramref name="type"/>, one number per component, where it's a
	/// constant the compiler evaluates: a number, <c>true</c> or <c>false</c>, one of those over every component of a
	/// vector (<c>float3 Tint = 1;</c>), <c>floatN( ... )</c>, <c>intN( ... )</c>, <c>uintN( ... )</c>, <c>boolN( ... )</c>
	/// or <c>{ ... }</c> of them, one per component (a constructor of one fills them all). Each is converted to the
	/// field's scalar as Slang does: an int truncated, a bool 0 or 1. Null for anything else.
	/// </summary>
	public static float[] Constant( string initializer, string type )
	{
		if ( initializer is null || Shape( type ) is not { } shape ) return null;
		var (scalar, components) = shape;
		var text = initializer.Trim();
		List<float> values;
		if ( Scalar( text ) is { } single )
		{
			values = [.. Enumerable.Repeat( single, components )];
		}
		else if ( Construction().Match( text ) is { Success: true } m )
		{
			if ( m.Groups["n"].Success && m.Groups["n"].Value[0] - '0' != components ) return null;
			values = [];
			foreach ( var argument in m.Groups["args"].Value.Split( ',' ) )
			{
				if ( Scalar( argument.Trim() ) is not { } value ) return null;
				values.Add( value );
			}

			if ( values.Count == 1 && m.Groups["n"].Success ) values = [.. Enumerable.Repeat( values[0], components )];
			if ( values.Count != components ) return null;
		}
		else
		{
			return null;
		}

		return [.. values.Select( v => scalar switch { "int" or "uint" => MathF.Truncate( v ), "bool" => v != 0 ? 1f : 0f, _ => v } )];
	}

	[GeneratedRegex( @"^(?:(?:float|int|uint|bool|half)(?<n>[1-4])\s*\((?<args>[^(){}]*)\)|\{(?<args>[^(){}]*)\})$" )]
	private static partial Regex Construction();

	/// <summary>A scalar constant: a number (with a <c>f</c>, <c>h</c>, <c>u</c> or <c>l</c> suffix, or hexadecimal), <c>true</c> or <c>false</c>; null otherwise.</summary>
	static float? Scalar( string text )
	{
		if ( text is "true" ) return 1;
		if ( text is "false" ) return 0;
		if ( HexNumber().Match( text ) is { Success: true } hex )
		{
			var value = ulong.TryParse( hex.Groups["digits"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h ) ? (float?)h : null;
			return hex.Groups["sign"].Value == "-" ? -value : value;
		}

		if ( !DecimalNumber().IsMatch( text ) ) return null;
		return float.TryParse( text.TrimEnd( 'f', 'F', 'h', 'H', 'u', 'U', 'l', 'L' ), NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : null;
	}

	[GeneratedRegex( @"^(?<sign>[-+]?)0[xX](?<digits>[0-9A-Fa-f]+)[uUlL]*$" )]
	private static partial Regex HexNumber();

	[GeneratedRegex( @"^[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?[fFhHuUlL]*$" )]
	private static partial Regex DecimalNumber();

	/// <summary>
	/// An initializer for a field of <paramref name="type"/> that gives it <paramref name="values"/> (numbers' text), as
	/// generated surfaces and converted shaders write one: <c>1</c>, <c>true</c>, <c>float3( 1, 1, 1 )</c>. Fewer values
	/// than components are filled with 0, more are dropped; null for a type that isn't a number or vector of them, or a
	/// value that isn't a number.
	/// </summary>
	public static string Initializer( string type, IReadOnlyList<string> values )
	{
		if ( Shape( type ) is not { } shape || values is null || values.Count == 0 || values.Any( v => Scalar( v.Trim() ) is null ) ) return null;
		var (scalar, components) = shape;
		var written = Enumerable.Range( 0, components ).Select( i =>
		{
			var value = i < values.Count ? values[i].Trim() : "0";
			if ( scalar == "bool" ) return Scalar( value ) is { } b && b != 0 ? "true" : "false";
			if ( scalar is "int" or "uint" && Scalar( value ) is { } n && n == MathF.Truncate( n ) && !value.StartsWith( "0x", StringComparison.OrdinalIgnoreCase ) ) return Format( n );
			return value;
		} ).ToList();
		return components == 1 ? written[0] : $"{type}( {string.Join( ", ", written )} )";
	}

	/// <summary>The closest of <paramref name="names"/> to <paramref name="name"/> within a few edits, or null.</summary>
	public static string Suggest( string name, IEnumerable<string> names )
	{
		string best = null;
		var bestDistance = int.MaxValue;
		foreach ( var candidate in names )
		{
			var distance = Distance( name.ToLowerInvariant(), candidate.ToLowerInvariant() );
			if ( distance < bestDistance )
			{
				best = candidate;
				bestDistance = distance;
			}
		}

		return best is not null && bestDistance <= Math.Max( 2, name.Length / 3 ) ? best : null;
	}

	/// <summary>Levenshtein distance.</summary>
	public static int Distance( string a, string b )
	{
		var previous = new int[b.Length + 1];
		var current = new int[b.Length + 1];
		for ( int j = 0; j <= b.Length; j++ ) previous[j] = j;
		for ( int i = 1; i <= a.Length; i++ )
		{
			current[0] = i;
			for ( int j = 1; j <= b.Length; j++ )
				current[j] = Math.Min( Math.Min( current[j - 1] + 1, previous[j] + 1 ), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1) );
			(previous, current) = (current, previous);
		}

		return previous[b.Length];
	}

	/// <summary>The hooks a surface may declare, by name.</summary>
	public static readonly IReadOnlyList<string> HookNames = ["Displace", "Vertex", "BuildVertex", "Light", "SunLight", "Composite", "ShadowOpacity", "ShadeLayers", "Shade"];
}

/// <summary>
/// The typed declaration vocabulary of a surface struct and its fields (docs/reference/borealis-slang-materials.md,
/// "Declaring a material"), translated to the attributes the material compiler, the editor and the model compiler read
/// (<see cref="SurfaceAttribute"/>). Unknown attributes, wrong arguments and unresolved names are problems, with a suggestion
/// where one is close. The compatibility vocabulary (<c>.vmat</c> feature and variable names, raw defines, render state rules)
/// is engine-internal: it's read the same everywhere, and each use is noted for the
/// declaration to refuse outside the engine's own shaders and generated ones.
/// </summary>
internal sealed partial class SurfaceVocabulary
{
	readonly string text;
	readonly string type;
	readonly List<string> legacyUses;
	readonly List<string> problems;
	readonly IReadOnlyCollection<string> fieldNames;

	public SurfaceVocabulary( string text, string type, List<string> legacyUses, IReadOnlyCollection<string> fieldNames, List<string> problems )
	{
		this.text = text;
		this.type = type;
		this.legacyUses = legacyUses;
		this.fieldNames = fieldNames;
		this.problems = problems;
	}

	void Problem( int index, string message ) => problems.Add( $"({Line( index )}): error: {message}" );

	/// <summary>The prefix a field's <c>[ParameterKey]</c> name is saved under in a .vmat, from the field's type.</summary>
	static string KeyPrefix( string fieldType, bool isTexture ) => isTexture ? "g_t" : fieldType switch { "float" => "g_fl", "bool" => "g_b", "int" or "uint" => "g_n", _ when fieldType.StartsWith( "float", StringComparison.Ordinal ) => "g_v", _ => "g_n" };

	/// <summary>A use of the engine-internal vocabulary: an error in an author's module, with the author form where there is one.</summary>
	void Legacy( int index, string written, string instead ) => legacyUses.Add( $"({Line( index )}): error: {written} is engine-internal material vocabulary{(instead is null ? "" : $"; {instead}")}" );

	int Line( int index )
	{
		var line = 1;
		for ( int i = 0; i < index && i < text.Length; i++ )
		{
			if ( text[i] == '\n' ) line++;
		}

		return line;
	}

	// The struct's vocabulary
	static readonly string[] StructNames = ["Material", "Blend", "DepthWrite", "NoDepthWrite", "NoDepthTest", "DepthBias", "TwoSided", "AlphaTest", "Translucent", "ClipDistances",
		"Features", "VertexLayout", "Stream", "StreamWhen", "Subsurface", "TwoLobeSpecular", "Transmissive", "AmbientOcclusionColorBleed", "DiffuseTwoSided", "ShaderFlag", "ShaderFlagIf", "ShaderFlagOf", "VertexPaint", "Hide"];
	static readonly string[] LegacyStructNames = ["Combiner", "Lighting", "AttributeExpression", "Inputs", "Vertex"];

	// A field's vocabulary
	static readonly string[] FieldNames = ["Group", "Subgroup", "Order", "Range", "Step", "Color", "Srgb", "Opacity", "Specialize", "ParameterKey", "Feature", "Options", "ShowIf", "When",
		"AlphaTest", "TwoSided", "Translucent", "DepthWrite", "DepthBias", "Blend", "BlendMap", "AlphaTestMap", "Pack", "PackWhen", "Channel", "Input", "InputKey", "InputOrder", "Process", "Suffix", "InputDefault", "InputFile", "InputSpace", "TextureAttribute"];
	static readonly string[] LegacyFieldNames = ["Source", "RenderState", "Rule", "Upgrade", "PackIf", "InputWith"];

	// A field or module global the engine binds
	static readonly string[] GlobalNames = ["Engine", "Attribute", "Sampler", "Srgb", "Specialized"];

	static readonly string[] BlendModes = System.Enum.GetNames<SurfaceBlend>();
	static readonly string[] FeatureSets = ["Common", "Sbox", "None"];
	static readonly string[] VertexLayouts = ["Common", "Standard", "Sbox", "None"];
	static readonly string[] Streams = ["Color", "VertexPaintBlend", "VertexPaintTint", "SecondaryUv"];
	static readonly string[] SubsurfaceModels = ["Preintegrated", "Wrap"];
	static readonly string[] TextureFormats = ["BC7", "BC6H", "BC4", "BC5", "DXT1", "DXT5", "ATI1N", "ATI2N", "RGBA8888", "RGBA16161616F", "R16F", "RG1616F", "A8", "I8", "IA88"];
	static readonly string[] ChannelOps = ["Box", "Box3", "AlphaWeighted", "PreserveCoverage", "HemiOctIsoRoughness"];
	static readonly string[] ImageOps = ["None", "Inverse", "NormalizeNormals", "Mod2XCenter", "Plain"];
	static readonly string[] ColorSpaces = ["Srgb", "Linear"];

	/// <summary>The engine resources <c>[Engine( EngineResource.X )]</c> names, and the attribute each is bound by.</summary>
	public static readonly IReadOnlyDictionary<string, string> EngineResources = new Dictionary<string, string>( StringComparer.Ordinal )
	{
		["FrameBufferCopy"] = "FrameBufferCopyTexture",
		["BrdfLookup"] = "BRDFLookup",
	};

	static readonly string[] Filters = ["Point", "Bilinear", "Trilinear", "Anisotropic"];
	static readonly string[] Addresses = ["Wrap", "Clamp", "Mirror", "Border"];

	/// <summary>
	/// Whether a name is in the vocabulary for globals the engine binds (what makes a field or global engine-bound). The old
	/// <c>[DrawAttribute]</c> counts, so it's reported where a binding's attributes are read (<see cref="Annotations"/>).
	/// </summary>
	public static bool BindsGlobal( WrittenAttribute a ) => a.Name is "Engine" or "Attribute" or "Sampler" or "DrawAttribute";

	bool Known( WrittenAttribute a, string[] names, string[] legacyNames, string where )
	{
		if ( names.Contains( a.Name ) ) return true;
		if ( legacyNames.Contains( a.Name ) )
		{
			Legacy( a.Index, $"{Where( where )}: [{a.Name}]", LegacyHint( a.Name ) );
			return true;
		}

		// The binding attribute on the struct, or a flag on a field: each says where it goes
		var flag = a.Name switch { "Attribute" => "ShaderFlag( \"Name\" )", "AttributeIf" => "ShaderFlagIf( \"Name\", condition )", "AttributeOf" => "ShaderFlagOf( \"Name\", expression )", _ => null };
		if ( where is null && (flag is not null || a.Name == "DrawAttribute") )
		{
			Problem( a.Index, $"{Where( where )}: [{a.Name}] {(flag is null ? "is [Attribute( \"Name\" )], which" : $"isn't a struct's: a flag the shader sets is [{flag}]; [Attribute( \"Name\" )]")} goes on a field or global, binding it to the draw's attribute Name" );
			return false;
		}

		if ( where is not null && a.Name is "ShaderFlag" or "ShaderFlagIf" or "ShaderFlagOf" )
		{
			Problem( a.Index, $"{Where( where )}: [{a.Name}] goes on the struct: it's a flag the shader sets; [Attribute( \"Name\" )] on a field binds it to the draw's attribute Name" );
			return false;
		}

		var suggestion = SurfaceSyntax.Suggest( a.Name, names );
		Problem( a.Index, $"{Where( where )}: [{a.Name}] isn't an attribute {(where is null ? "a surface struct takes" : "a surface field takes")}{(suggestion is null ? "" : $": did you mean [{suggestion}]?")}" );
		return false;
	}

	static string LegacyHint( string name ) => name switch
	{
		"Combiner" or "Lighting" => "use the lighting capabilities ([Subsurface( SubsurfaceModel.X )], [TwoLobeSpecular], [Transmissive], [AmbientOcclusionColorBleed], [DiffuseTwoSided])",
		"Source" => "use [ParameterKey( \"Name\" )] for a saved value under another name",
		"RenderState" => "use [AlphaTest], [TwoSided], [Blend( BlendMode.X )], [BlendMap( ... )] or [AlphaTestMap( ... )] on the field",
		"Vertex" => "use [VertexLayout( VertexLayout.X )], [Stream( Stream.X )] and [StreamWhen( Stream.X, Field )]",
		"PackIf" => "use [PackWhen( TextureFormat.X, Field )] with [Channel( ... )]",
		"InputWith" or "Inputs" => "use [Input( Inputs.X, \"Group\", order, item )] with [Process], [Suffix], [InputDefault], [InputFile], [InputSpace] and [InputKey]",
		"AttributeExpression" => "use [ShaderFlagOf( \"Name\", \"expression\" )] over the struct's fields",
		_ => null,
	};

	string Where( string field ) => field is null ? type : $"{type}.{field}";

	string Enum( WrittenAttribute a, int index, string enumType, string[] members, string field )
	{
		var argument = a[index];
		var member = SurfaceSyntax.Member( argument, enumType );
		if ( member is not null && members.Contains( member ) ) return member;
		var written = member ?? argument ?? "nothing";
		var suggestion = SurfaceSyntax.Suggest( member ?? argument ?? "", members );
		Problem( a.Index, $"{Where( field )}: [{a.Name}] takes {enumType}.{string.Join( $", {enumType}.", members )}, not {written}{(suggestion is null ? "" : $": did you mean {enumType}.{suggestion}?")}" );
		return null;
	}

	string Text( WrittenAttribute a, int index, string field )
	{
		if ( SurfaceSyntax.String( a[index] ) is { } s ) return s;
		Problem( a.Index, $"{Where( field )}: [{a.Name}] takes a string{(index > 0 ? $" as argument {index + 1}" : "")}, not {a[index] ?? "nothing"}" );
		return null;
	}

	float? Number( WrittenAttribute a, int index, string field )
	{
		if ( SurfaceSyntax.Number( a[index] ) is { } n ) return n;
		Problem( a.Index, $"{Where( field )}: [{a.Name}] takes a number{(index > 0 ? $" as argument {index + 1}" : "")}, not {a[index] ?? "nothing"}" );
		return null;
	}

	bool Count( WrittenAttribute a, int min, int max, string field )
	{
		if ( a.Arguments.Count >= min && a.Arguments.Count <= max ) return true;
		var expected = min == max ? $"{min}" : $"{min} to {max}";
		Problem( a.Index, $"{Where( field )}: [{a.Name}] takes {expected} argument{(max == 1 ? "" : "s")}, not {a.Arguments.Count}" );
		return false;
	}

	/// <summary>A condition over the fields: a string expression or a field's name, its names checked against the fields.</summary>
	string Condition( WrittenAttribute a, int index, string field )
	{
		var argument = a[index];
		var condition = SurfaceSyntax.String( argument ) ?? (argument is not null && Regex.IsMatch( argument, @"^[A-Za-z_]\w*$" ) ? argument : null);
		if ( condition is null )
		{
			Problem( a.Index, $"{Where( field )}: [{a.Name}] takes a field's name or a condition string, not {argument ?? "nothing"}" );
			return null;
		}

		foreach ( Match name in Identifier().Matches( condition ) )
		{
			if ( fieldNames.Contains( name.Value ) || name.Value is "true" or "false" || name.Value.StartsWith( "F_", StringComparison.Ordinal ) || name.Value.StartsWith( "S_", StringComparison.Ordinal ) ) continue;
			var suggestion = SurfaceSyntax.Suggest( name.Value, fieldNames );
			Problem( a.Index, $"{Where( field )}: [{a.Name}]: {name.Value} isn't a field of {type}{(suggestion is null ? "" : $": did you mean {suggestion}?")}" );
		}

		return condition;
	}

	[GeneratedRegex( @"(?<![\w.])[A-Za-z_]\w*\b(?!\s*\()" )]
	private static partial Regex Identifier();

	/// <summary>The struct's attributes, translated; the lighting defines and clip distances they set.</summary>
	public (List<SurfaceAttribute> Attributes, List<(string Name, string Value)> Defines, int ClipDistances) Struct( IEnumerable<WrittenAttribute> written, bool buildsVertices, bool surface )
	{
		var attributes = new List<SurfaceAttribute>();
		var defines = new List<(string, string)>();
		var clip = 0;
		string features = null;
		var vertex = new List<string>();
		string layout = null;
		var hasVertexString = false;
		foreach ( var a in written )
		{
			if ( !Known( a, StructNames, LegacyStructNames, null ) ) continue;
			switch ( a.Name )
			{
				// Hide: kept out of the editor's shader picker (MaterialDeclaration.Hidden), nothing to the material
				case "Material" or "Hide":
					Count( a, 0, 0, null );
					break;
				case "Blend":
					if ( Count( a, 1, 1, null ) && Enum( a, 0, "BlendMode", BlendModes, null ) is { } mode ) attributes.Add( new( "Blend", [mode] ) );
					break;
				case "DepthWrite" or "NoDepthWrite" or "NoDepthTest" or "TwoSided" or "AlphaTest" or "Translucent":
					if ( Count( a, 0, 0, null ) ) attributes.Add( new( a.Name, [] ) );
					break;
				case "DepthBias":
					if ( Count( a, 2, 2, null ) && Number( a, 0, null ) is { } constant && Number( a, 1, null ) is { } slope ) attributes.Add( new( "DepthBias", [SurfaceSyntax.Format( constant ), SurfaceSyntax.Format( slope )] ) );
					break;
				case "ClipDistances":
					if ( Count( a, 1, 1, null ) && Number( a, 0, null ) is { } n )
					{
						if ( n is < 1 or > 4 || n != MathF.Floor( n ) ) Problem( a.Index, $"{type}: [ClipDistances( n )] takes 1 to 4" );
						else clip = (int)n;
					}

					break;
				case "Features":
					if ( Count( a, 1, 1, null ) && Enum( a, 0, "FeatureSet", FeatureSets, null ) is { } set ) features = set;
					break;
				case "VertexLayout":
					if ( Count( a, 1, 1, null ) && Enum( a, 0, "VertexLayout", VertexLayouts, null ) is { } l )
					{
						layout = l;
						if ( l != "None" ) vertex.Add( l );
					}

					break;
				case "Stream":
					if ( Count( a, 1, 1, null ) && Enum( a, 0, "Stream", Streams, null ) is { } stream ) vertex.Add( stream );
					break;
				case "StreamWhen":
					if ( Count( a, 2, 2, null ) && Enum( a, 0, "Stream", Streams, null ) is { } conditional && Condition( a, 1, null ) is { } when ) vertex.Add( $"{conditional} if {when}" );
					break;
				case "Subsurface":
					if ( Count( a, 1, 1, null ) && Enum( a, 0, "SubsurfaceModel", SubsurfaceModels, null ) is { } model )
						defines.Add( ("S_SUBSURFACE_SCATTERING", model == "Wrap" ? "SUBSURFACE_SCATTERING_WRAP" : "SUBSURFACE_SCATTERING_PREINTEGRATED") );
					break;
				case "TwoLobeSpecular":
					if ( Count( a, 0, 0, null ) ) defines.Add( ("S_TWO_LOBE_SPECULAR", "1") );
					break;
				case "Transmissive":
					if ( Count( a, 0, 0, null ) ) defines.Add( ("S_TRANSMISSIVE", "1") );
					break;
				case "AmbientOcclusionColorBleed":
					if ( Count( a, 0, 0, null ) ) defines.Add( ("S_AMBIENT_OCCLUSION_COLOR_BLEED", "1") );
					break;
				case "DiffuseTwoSided":
					if ( Count( a, 0, 0, null ) ) defines.Add( ("S_DIFFUSE_TWO_SIDED", "1") );
					break;
				// A flag the shader sets: kept under the vfx attribute's names
				case "ShaderFlag":
					if ( Count( a, 1, 1, null ) && Text( a, 0, null ) is { } name ) attributes.Add( new( "Attribute", [name] ) );
					break;
				case "ShaderFlagIf" or "ShaderFlagOf":
					if ( Count( a, 2, 2, null ) && Text( a, 0, null ) is { } attribute && Condition( a, 1, null ) is { } condition ) attributes.Add( new( a.Name == "ShaderFlagIf" ? "AttributeIf" : "AttributeOf", [attribute, condition] ) );
					break;
				case "Combiner" or "Lighting":
					if ( Count( a, 1, 1, null ) && Text( a, 0, null ) is { } list ) defines.AddRange( ShaderDeclaration.Defines( list ) );
					break;
				case "AttributeExpression":
					if ( Count( a, 2, 2, null ) && Text( a, 0, null ) is { } expressionName && Text( a, 1, null ) is { } expression ) attributes.Add( new( "AttributeExpression", [expressionName, expression] ) );
					break;
				case "VertexPaint":
					// Expanded once the field's range is known (ShaderDeclaration)
					if ( Count( a, 1, 1, null ) && Condition( a, 0, null ) is { } layers )
					{
						if ( !fieldNames.Contains( layers ) ) Problem( a.Index, $"{type}: [VertexPaint] takes the field that counts the layers past the first, not {a[0]}" );
						else attributes.Add( new( "VertexPaint", [layers] ) );
					}

					break;
				case "Inputs":
					if ( Count( a, 1, 1, null ) && Text( a, 0, null ) is { } inputs ) attributes.Add( new( "Inputs", [inputs] ) );
					break;
				case "Vertex":
					if ( Count( a, 1, 1, null ) && Text( a, 0, null ) is { } inputsText )
					{
						hasVertexString = true;
						attributes.Add( new( "Vertex", [inputsText] ) );
					}

					break;
			}
		}

		// The defaults: the common feature set, and the common vertex layout for a surface whose vertices are the mesh's
		if ( surface ) features ??= "Common";
		if ( features is not null and not "None" ) attributes.Insert( 0, new( "Features", [features] ) );
		if ( surface && layout is null && !buildsVertices && !hasVertexString ) vertex.Insert( 0, "Common" );
		if ( vertex.Count > 0 && !hasVertexString ) attributes.Add( new( "Vertex", [string.Join( ", ", vertex )] ) );
		return (attributes, defines, clip);
	}

	sealed class InputDeclaration
	{
		public string Key;
		public string Group;
		public float? Order;
		public float? Item;
		public string Processor;
		public string Space;
		public string Suffix;
		public float[] Default;
		public string File;
		public int Index;
	}

	/// <summary>
	/// A field's attributes, translated (<paramref name="declaredInputs"/>: every <c>Inputs.X</c> the struct declares, for checking the
	/// references to them). <paramref name="fieldType"/> is the type as written. Its initializer is its default (a <c>Default</c>
	/// attribute of the values it evaluates to, <see cref="SurfaceSyntax.Constant"/>); one the compiler doesn't evaluate is a
	/// problem, but for a scalar's, which Slang's reflection may still give (<see cref="MaterialReflection"/>).
	/// </summary>
	public List<SurfaceAttribute> Field( string field, string fieldType, IReadOnlyList<WrittenAttribute> written, IReadOnlySet<string> declaredInputs, WrittenInitializer initializer = null, string layer = null )
	{
		var attributes = new List<SurfaceAttribute>();
		string group = null, subgroup = null;
		float? groupOrder = null, subgroupOrder = null, itemOrder = null;
		string key = null;
		var feature = false;
		var isTexture = fieldType is "Texture2D" or "TextureCube" or "Rma" || fieldType.StartsWith( "Texture2D<", StringComparison.Ordinal );
		var isBool = fieldType == "bool";
		var isInt = fieldType is "int" or "uint";
		var packs = new List<(string Format, string Condition, List<string> Channels, int Index)>();
		var inputs = new Dictionary<string, InputDeclaration>( StringComparer.Ordinal );
		InputDeclaration Input( WrittenAttribute a )
		{
			var name = SurfaceSyntax.Member( a[0], "Inputs" );
			if ( name is null )
			{
				Problem( a.Index, $"{Where( field )}: [{a.Name}] takes Inputs.Name first, not {a[0] ?? "nothing"}" );
				return null;
			}

			if ( !inputs.TryGetValue( name, out var input ) ) inputs[name] = input = new InputDeclaration { Index = a.Index };
			return input;
		}

		foreach ( var a in written )
		{
			if ( a.Name == "Default" )
			{
				DefaultIsGone( a, Where( field ), fieldType );
				continue;
			}

			if ( !Known( a, FieldNames, LegacyFieldNames, field ) ) continue;
			switch ( a.Name )
			{
				case "Group":
					if ( Count( a, 1, 3, field ) )
					{
						group = Text( a, 0, field );
						if ( a.Arguments.Count > 1 ) groupOrder = Number( a, 1, field );
						if ( a.Arguments.Count > 2 ) itemOrder = Number( a, 2, field );
					}

					break;
				case "Subgroup":
					if ( Count( a, 1, 2, field ) )
					{
						subgroup = Text( a, 0, field );
						if ( a.Arguments.Count > 1 ) subgroupOrder = Number( a, 1, field );
					}

					break;
				case "Order":
					if ( Count( a, 1, 1, field ) ) itemOrder = Number( a, 0, field );
					break;
				case "Step":
					if ( Count( a, 1, 1, field ) && Number( a, 0, field ) is { } step )
					{
						if ( SurfaceSyntax.Shape( fieldType ) is not { Scalar: not "bool" } ) Problem( a.Index, $"{Where( field )}: [Step] requires a numeric field" );
						else if ( step <= 0 || !float.IsFinite( step ) ) Problem( a.Index, $"{Where( field )}: [Step] takes a positive, finite number" );
						else attributes.Add( new( "Step", [SurfaceSyntax.Format( step )] ) );
					}
					break;
				case "Range":
					if ( Count( a, 2, 2, field ) && Number( a, 0, field ) is { } min && Number( a, 1, field ) is { } max ) attributes.Add( new( "Range", [SurfaceSyntax.Format( min ), SurfaceSyntax.Format( max )] ) );
					break;
				case "Srgb" when a.Arguments.Count > 0:
					// Srgb( false ): a texture read as stored, whatever its recipe's colour space
					if ( !Count( a, 1, 1, field ) ) break;
					if ( a[0].Trim() is "true" or "false" ) attributes.Add( new( "Srgb", [a[0].Trim()] ) );
					else Problem( a.Index, $"{Where( field )}: [Srgb] takes true or false, not {a[0]}" );
					break;
				case "Color" or "Srgb" or "Opacity" or "Specialize":
					if ( Count( a, 0, 0, field ) ) attributes.Add( new( a.Name, [] ) );
					break;
				case "ParameterKey":
					if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } k )
					{
						if ( !Regex.IsMatch( k, @"^[A-Za-z_]\w*$" ) ) Problem( a.Index, $"{Where( field )}: [ParameterKey] takes a name, not \"{k}\"" );
						else if ( Regex.Match( k, @"^g_(?:fl|v|b|n|t)(?=[A-Z_])" ) is { Success: true } prefixed )
						{
							// The prefix is added from the field's type, so g_flX would be saved as g_flg_flX and never get the .vmat's value
							var name = k[prefixed.Length..];
							Problem( a.Index, $"{Where( field )}: [ParameterKey] takes the name without a g_ prefix, which the engine adds from the field's type: [ParameterKey( \"{name}\" )] keeps a .vmat value saved as {KeyPrefix( fieldType, isTexture )}{name}" );
						}
						else key = k;
					}

					break;
				case "Feature":
					if ( a.Arguments.Count == 0 )
					{
						if ( !isBool && !isInt ) Problem( a.Index, $"{Where( field )}: [Feature] is for a bool or int field" );
						feature = true;
					}
					else
					{
						Legacy( a.Index, $"{Where( field )}: [Feature( \"{SurfaceSyntax.String( a[0] )}\" )] (a .vmat feature name)", "[Feature] alone makes the field's own" );
						if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } name ) attributes.Add( new( "Feature", [name] ) );
					}

					break;
				case "Options":
					if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } options ) attributes.Add( new( "Options", [options] ) );
					break;
				case "ShowIf" or "When":
					if ( Count( a, 1, 1, field ) && Condition( a, 0, field ) is { } condition ) attributes.Add( new( a.Name, [condition] ) );
					break;
				case "AlphaTest" or "TwoSided" or "Translucent" or "DepthWrite" or "DepthBias":
					if ( Count( a, 0, 0, field ) )
					{
						if ( !isBool && !isInt && fieldType != "float" ) Problem( a.Index, $"{Where( field )}: [{a.Name}] on a field is for a bool: its value is the state" );
						else attributes.Add( new( "RenderState", [a.Name] ) );
					}

					break;
				case "Blend" when a.Arguments.Count == 0:
					// An int field whose value is the blend mode itself
					if ( !isInt ) Problem( a.Index, $"{Where( field )}: [Blend] alone is for an int field whose value is the blend mode; a bool takes [Blend( BlendMode.X )]" );
					else attributes.Add( new( "RenderState", ["Blend"] ) );
					break;
				case "Blend":
					if ( Count( a, 1, 1, field ) && Enum( a, 0, "BlendMode", BlendModes, field ) is { } mode )
					{
						if ( !isBool ) Problem( a.Index, $"{Where( field )}: [Blend( mode )] on a field is for a bool (true blends so); an int picks from a [BlendMap( ... )]" );
						else attributes.Add( new( "RenderState", [$"Blend: {mode}"] ) );
					}

					break;
				case "BlendMap" or "AlphaTestMap":
					if ( a.Arguments.Count == 0 )
					{
						Problem( a.Index, $"{Where( field )}: [{a.Name}] takes a value for each of the field's values" );
						break;
					}

					if ( !isInt ) Problem( a.Index, $"{Where( field )}: [{a.Name}] is for an int field: its value picks one" );
					var map = a.Name == "BlendMap"
						? Enumerable.Range( 0, a.Arguments.Count ).Select( i => Enum( a, i, "BlendMode", BlendModes, field ) ).ToList()
						: a.Arguments.Select( v => v.Trim() is "true" or "false" ? v.Trim() : null ).ToList();
					if ( a.Name == "AlphaTestMap" && map.Any( v => v is null ) ) Problem( a.Index, $"{Where( field )}: [AlphaTestMap] takes true or false for each value" );
					if ( map.All( v => v is not null ) ) attributes.Add( new( "RenderState", [$"{(a.Name == "BlendMap" ? "Blend" : "AlphaTest")}: {string.Join( ", ", map )}"] ) );
					break;
				case "Pack":
					// The legacy form, a recipe string and a format string (what generated and converted shaders write)
					if ( SurfaceSyntax.String( a[0] ) is not null )
					{
						Legacy( a.Index, $"{Where( field )}: [Pack( \"recipe\", \"format\" )]", "use [Pack( TextureFormat.X )] with [Channel( ... )]" );
						if ( Count( a, 2, 2, field ) && Text( a, 0, field ) is { } channels && Text( a, 1, field ) is { } legacyFormat ) attributes.Add( new( "Pack", [channels, legacyFormat] ) );
						break;
					}

					if ( Count( a, 1, 1, field ) && Enum( a, 0, "TextureFormat", TextureFormats, field ) is { } format ) packs.Add( (format, null, [], a.Index) );
					break;
				case "PackWhen":
					if ( Count( a, 2, 2, field ) && Enum( a, 0, "TextureFormat", TextureFormats, field ) is { } whenFormat && Condition( a, 1, field ) is { } packCondition ) packs.Add( (whenFormat, packCondition, [], a.Index) );
					break;
				case "Channel":
					// Channels before any [Pack] make a BC7 texture
					if ( packs.Count == 0 ) packs.Add( ("BC7", null, [], a.Index) );
					if ( Channel( a, field, declaredInputs, layer ) is { } channel ) packs[^1].Channels.Add( channel );
					break;
				case "Input":
					if ( Count( a, 2, 4, field ) && Input( a ) is { } declared && Text( a, 1, field ) is { } label )
					{
						declared.Group = label;
						declared.Order = a.Arguments.Count > 2 ? Number( a, 2, field ) : null;
						declared.Item ??= a.Arguments.Count > 3 ? Number( a, 3, field ) : null;
					}

					break;
				case "InputOrder":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } ordered ) ordered.Item = Number( a, 1, field );
					break;
				case "InputKey":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } keyed && Text( a, 1, field ) is { } inputKey ) keyed.Key = inputKey;
					break;
				case "Process":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } processed && Enum( a, 1, "ImageOp", ImageOps, field ) is { } op ) processed.Processor = op == "Plain" ? "\"\"" : op;
					break;
				case "Suffix":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } suffixed && Text( a, 1, field ) is { } suffix )
					{
						if ( !suffix.StartsWith( '_' ) ) Problem( a.Index, $"{Where( field )}: [Suffix] takes a file ending that starts with _, not \"{suffix}\"" );
						else suffixed.Suffix = suffix;
					}

					break;
				case "InputDefault":
					if ( Count( a, 2, 5, field ) && Input( a ) is { } defaulted )
					{
						var values = Enumerable.Range( 1, a.Arguments.Count - 1 ).Select( i => Number( a, i, field ) ).ToList();
						if ( values.All( v => v is not null ) ) defaulted.Default = values.Select( v => v.Value ).ToArray();
					}

					break;
				case "InputFile":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } filed && Text( a, 1, field ) is { } file ) filed.File = file;
					break;
				case "InputSpace":
					if ( Count( a, 2, 2, field ) && Input( a ) is { } spaced && Enum( a, 1, "ColorSpace", ColorSpaces, field ) is { } space ) spaced.Space = space;
					break;
				case "TextureAttribute":
					if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } textureAttribute ) attributes.Add( new( "TextureAttribute", [textureAttribute] ) );
					break;

				// The legacy vocabulary, as the material compiler reads it
				case "Source":
					if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } source ) attributes.Add( new( "Source", [source] ) );
					break;
				case "RenderState":
					if ( Count( a, 1, 1, field ) && Text( a, 0, field ) is { } rule ) attributes.Add( new( "RenderState", [rule] ) );
					break;
				case "Rule":
					if ( Count( a, 2, 2, field ) && Text( a, 0, field ) is { } r && Text( a, 1, field ) is { } message ) attributes.Add( new( "Rule", [r, message] ) );
					break;
				case "Upgrade":
					if ( Count( a, 1, 1, field ) && Number( a, 0, field ) is { } upgrade ) attributes.Add( new( "Upgrade", [SurfaceSyntax.Format( upgrade )] ) );
					break;
				case "PackIf":
					if ( Count( a, 3, 3, field ) && Text( a, 0, field ) is { } c && Text( a, 1, field ) is { } f && Text( a, 2, field ) is { } w ) attributes.Add( new( "PackIf", [c, f, w] ) );
					break;
				case "InputWith":
					if ( Count( a, 2, 3, field ) && Text( a, 0, field ) is { } n && Text( a, 1, field ) is { } g ) attributes.Add( new( "InputWith", [n, g, a.Arguments.Count > 2 ? Text( a, 2, field ) ?? "" : ""] ) );
					break;
			}
		}

		if ( initializer is not null )
		{
			if ( isTexture ) Problem( initializer.Index, $"{Where( field )}: a {fieldType} takes no initializer: its default is the material's texture, or its inputs' defaults" );
			else if ( SurfaceSyntax.Constant( initializer.Text, fieldType ) is { } values ) attributes.Add( new( "Default", [.. values.Select( SurfaceSyntax.Format )] ) );
			else if ( SurfaceSyntax.Shape( fieldType ) is { Components: > 1 } ) Problem( initializer.Index, NotConstant( Where( field ), fieldType, initializer.Text ) );
		}

		if ( group is not null || subgroup is not null || itemOrder is not null )
		{
			if ( group is null ) Problem( written.First( a => a.Name is "Subgroup" or "Order" ).Index, $"{Where( field )}: [Subgroup] and [Order] place a field within its [Group( ... )]" );
			else attributes.Insert( 0, new( "Group", [GroupText( group, groupOrder, subgroup, subgroupOrder, itemOrder )] ) );
		}

		if ( feature )
		{
			var name = "F_" + UpperSnake( key ?? field );
			attributes.Add( new( "Feature", [name] ) );
		}
		else if ( key is not null )
		{
			var prefix = KeyPrefix( fieldType, isTexture );
			attributes.Add( new( "Source", [prefix + key] ) );
			attributes.Add( new( "ParameterKey", [key] ) );
		}

		if ( (packs.Count > 0 || inputs.Count > 0) && !isTexture ) Problem( written.First( a => a.Name is "Pack" or "PackWhen" or "Channel" or "Input" or "InputKey" or "InputOrder" or "Process" or "Suffix" or "InputDefault" or "InputFile" or "InputSpace" ).Index, $"{Where( field )}: a texture recipe is for a Texture2D or TextureCube field" );
		foreach ( var (format, condition, channels, index) in packs.OrderBy( p => p.Condition is null ? 1 : 0 ) )
		{
			if ( channels.Count == 0 )
			{
				Problem( index, $"{Where( field )}: a [Pack] needs its [Channel( ... )]s after it" );
				continue;
			}

			var joined = string.Join( "; ", channels );
			attributes.Add( condition is null ? new( "Pack", [joined, format] ) : new( "PackIf", [joined, format, condition] ) );
		}

		foreach ( var (name, input) in inputs )
		{
			// Without an [Input], the input keeps its convention's place in the field's pane and changes the rest
			if ( input.Group is null && input.Item is not null )
			{
				Problem( input.Index, $"{Where( field )}: [InputOrder( Inputs.{name}, ... )] places an input an [Input( Inputs.{name}, \"Group\", ... )] declares" );
				continue;
			}

			var settings = new List<string>();
			if ( input.Processor is not null ) settings.Add( input.Processor );
			if ( input.Space is not null ) settings.Add( input.Space );
			if ( input.Suffix is not null ) settings.Add( input.Suffix );
			if ( input.Default is not null || input.File is not null )
			{
				var values = input.Default ?? [1, 1, 1];
				var count = values.Length == 1 ? "" : values.Length.ToString( CultureInfo.InvariantCulture );
				var numbers = string.Join( ", ", values.Select( SurfaceSyntax.Format ) );
				settings.Add( input.File is null ? $"Default{count}( {numbers} )" : $"Default{count}AndFile( {numbers}, \"{input.File}\" )" );
			}

			var pane = input.Group is not null ? GroupText( input.Group, input.Order, null, null, input.Item )
				: group is null ? "" : $"{GroupText( group, groupOrder, subgroup, subgroupOrder, itemOrder )}/{SurfaceDeclarations.InputConvention( name, layer ).Order}";
			attributes.Add( new( "InputWith", [input.Key ?? "Texture" + name, pane, string.Join( "; ", settings )] ) );
		}

		return attributes;
	}

	/// <summary>
	/// A <c>[Channel( Mask.RGB, [ChannelOp.X,] Inputs.A, ... [, ColorSpace.Y] )]</c> as a pack's channel text. In a layer
	/// struct's member the inputs carry the instance's name (<paramref name="layer"/>) after the conventional one.
	/// </summary>
	string Channel( WrittenAttribute a, string field, IReadOnlySet<string> declaredInputs, string layer )
	{
		if ( a.Arguments.Count < 2 )
		{
			Problem( a.Index, $"{Where( field )}: [Channel] takes Mask.X and the Inputs.Y it's made from" );
			return null;
		}

		var mask = SurfaceSyntax.Member( a[0], "Mask" );
		if ( mask is null || mask.Length == 0 || mask.Any( c => !"RGBA".Contains( c ) ) || !"RGBA".Contains( mask, StringComparison.Ordinal ) && mask is not ("RA" or "GA" or "BA" or "RB" or "GB") )
		{
			Problem( a.Index, $"{Where( field )}: [Channel] takes a mask of R, G, B and A first (Mask.RGB), not {a[0]}" );
			return null;
		}

		var at = 1;
		string op = null;
		if ( SurfaceSyntax.Member( a[at], "ChannelOp" ) is not null )
		{
			op = Enum( a, at, "ChannelOp", ChannelOps, field );
			if ( op is null ) return null;
			at++;
		}

		string space = null;
		var last = a.Arguments.Count;
		if ( SurfaceSyntax.Member( a[last - 1], "ColorSpace" ) is not null )
		{
			space = Enum( a, last - 1, "ColorSpace", ColorSpaces, field );
			last--;
		}

		var names = new List<string>();
		for ( int i = at; i < last; i++ )
		{
			var input = SurfaceSyntax.Member( a[i], "Inputs" );
			if ( input is null )
			{
				Problem( a.Index, $"{Where( field )}: [Channel] reads Inputs.Name, not {a[i]}" );
				return null;
			}

			var unsuffixed = layer is not null && input.EndsWith( layer, StringComparison.Ordinal ) ? input[..^layer.Length] : null;
			if ( !declaredInputs.Contains( input ) && !SurfaceDeclarations.IsConventionalInput( input ) && !(unsuffixed is not null && SurfaceDeclarations.ConventionalInputs.Contains( unsuffixed )) )
			{
				var written = unsuffixed ?? input;
				var suggestion = SurfaceSyntax.Suggest( written, declaredInputs.Concat( SurfaceDeclarations.ConventionalInputs ) );
				Problem( a.Index, $"{Where( field )}: Inputs.{written} isn't a conventional input ({string.Join( ", ", SurfaceDeclarations.ConventionalInputs )}) or one an [Input( Inputs.{written}, ... )] declares{(suggestion is null ? "" : $": did you mean Inputs.{suggestion}?")}" );
				return null;
			}

			names.Add( input );
		}

		if ( names.Count == 0 )
		{
			Problem( a.Index, $"{Where( field )}: [Channel] reads at least one Inputs.Name" );
			return null;
		}

		var source = op is null or "Box" && names.Count == 1 ? names[0] : $"{(op == "HemiOctIsoRoughness" ? "HemiOctIsoRoughness_RG_B" : op ?? "Box")}( {string.Join( ", ", names )} )";
		return $"{mask}: {source}{(space is null ? "" : " " + space)}";
	}

	static string GroupText( string group, float? order, string subgroup, float? subgroupOrder, float? item )
	{
		var text = new StringBuilder( group );
		if ( order is { } o ) text.Append( ',' ).Append( SurfaceSyntax.Format( o ) );
		if ( subgroup is not null )
		{
			text.Append( '/' ).Append( subgroup );
			if ( subgroupOrder is { } so ) text.Append( ',' ).Append( SurfaceSyntax.Format( so ) );
		}

		if ( item is { } i ) text.Append( '/' ).Append( SurfaceSyntax.Format( i ) );
		return text.ToString();
	}

	/// <summary>A <c>[Default( ... )]</c>, which initializers replaced: a problem that says what to write instead.</summary>
	void DefaultIsGone( WrittenAttribute a, string where, string fieldType )
	{
		var name = where[(where.LastIndexOf( '.' ) + 1)..];
		var instead = SurfaceSyntax.Initializer( fieldType, a.Arguments ) is { } value ? $": {fieldType} {name} = {value};" : "";
		Problem( a.Index, $"{where}: [Default] is gone: a field's default is its initializer, so use an initializer instead{instead}" );
	}

	/// <summary>
	/// A layer struct's instance's attributes (<c>[Group( "Material B", 10 ), When( "ExtraLayers >= 1" )] BlendLayer B;</c>):
	/// those its members take unless they write their own (<c>Group</c>, <c>Subgroup</c>, <c>When</c>, <c>ShowIf</c>), the
	/// members it hides (<c>[Hide( Member, ... )]</c>), and what it gives one member (<c>[TextureAttribute( Member, "Name" )]</c>,
	/// and in the engine's shaders <c>[Source( Member, "key" )]</c>).
	/// </summary>
	public (List<WrittenAttribute> Inherited, HashSet<string> Hidden, Dictionary<string, List<WrittenAttribute>> Given) Instance( string field, IReadOnlyList<WrittenAttribute> written, IReadOnlyCollection<string> members )
	{
		var inherited = new List<WrittenAttribute>();
		var hidden = new HashSet<string>( StringComparer.Ordinal );
		var given = new Dictionary<string, List<WrittenAttribute>>( StringComparer.Ordinal );
		string MemberOf( WrittenAttribute a, int index )
		{
			var name = a[index]?.Trim();
			if ( name is not null && members.Contains( name ) ) return name;
			var suggestion = SurfaceSyntax.Suggest( name ?? "", members );
			Problem( a.Index, $"{Where( field )}: [{a.Name}] names a member of the layer struct ({string.Join( ", ", members )}), not {name ?? "nothing"}{(suggestion is null ? "" : $": did you mean {suggestion}?")}" );
			return null;
		}

		foreach ( var a in written )
		{
			switch ( a.Name )
			{
				case "Group" or "Subgroup" or "When" or "ShowIf":
					inherited.Add( a );
					break;
				case "Hide":
					if ( a.Arguments.Count == 0 ) Problem( a.Index, $"{Where( field )}: [Hide] names the members the instance leaves out of the material editor" );
					for ( int i = 0; i < a.Arguments.Count; i++ )
					{
						if ( MemberOf( a, i ) is { } member ) hidden.Add( member );
					}

					break;
				case "TextureAttribute" or "Source":
					if ( a.Name == "Source" ) Legacy( a.Index, $"{Where( field )}: [Source( Member, \"key\" )] (a .vmat key)", "use [ParameterKey( \"Name\" )] on the layer struct's member" );

					if ( Count( a, 2, 2, field ) && MemberOf( a, 0 ) is { } target )
					{
						if ( !given.TryGetValue( target, out var list ) ) given[target] = list = [];
						list.Add( new WrittenAttribute( a.Name, [a[1]], a.Index ) );
					}

					break;
				default:
					Problem( a.Index, $"{Where( field )}: a layer struct's field takes [Group], [Subgroup], [When], [ShowIf], [Hide( Member )] and [TextureAttribute( Member, \"Name\" )]; its members take the rest, not [{a.Name}]" );
					break;
			}
		}

		return (inherited, hidden, given);
	}

	/// <summary>The problem of an initializer the compiler doesn't evaluate (<paramref name="where"/>: <c>Struct.Field</c>).</summary>
	internal static string NotConstant( string where, string fieldType, string initializer ) =>
		$"{where}: its initializer ({initializer}) isn't a constant the compiler evaluates: write a number, true or false{(SurfaceSyntax.Shape( fieldType ) is { Components: > 1 } ? $", or {fieldType}( ... ) of them, one per component" : "")}";

	/// <summary><c>UseDetailTexture</c> as <c>USE_DETAIL_TEXTURE</c>.</summary>
	public static string UpperSnake( string name )
	{
		var text = new StringBuilder();
		for ( int i = 0; i < name.Length; i++ )
		{
			var c = name[i];
			if ( i > 0 && char.IsUpper( c ) && (char.IsLower( name[i - 1] ) || (i + 1 < name.Length && char.IsLower( name[i + 1] ) && char.IsUpper( name[i - 1] ))) ) text.Append( '_' );
			text.Append( char.ToUpperInvariant( c ) );
		}

		return text.ToString();
	}

	/// <summary>
	/// The vfx annotations of an engine-bound field's or global's attributes (<c>[Engine( EngineResource.X )]</c>,
	/// <c>[Attribute( "Name" )]</c>, <c>[Sampler( Filter.X, Address.Y, anisotropy )]</c>, <c>[Srgb]</c>,
	/// <c>[Specialized]</c>) and its initializer (its <c>Default</c>), or null with a problem.
	/// </summary>
	public string Annotations( string name, IEnumerable<WrittenAttribute> written, string type = null, WrittenInitializer initializer = null )
	{
		var text = new StringBuilder();
		var ok = true;
		foreach ( var a in written )
		{
			if ( a.Name == "Default" )
			{
				DefaultIsGone( a, name, type );
				ok = false;
				continue;
			}

			if ( a.Name == "DrawAttribute" )
			{
				Problem( a.Index, $"{name}: [DrawAttribute] is [Attribute( \"Name\" )], binding it to the draw's attribute Name" );
				ok = false;
				continue;
			}

			if ( a.Name is "ShaderFlag" or "ShaderFlagIf" or "ShaderFlagOf" )
			{
				Problem( a.Index, $"{name}: [{a.Name}] goes on the struct: it's a flag the shader sets" );
				ok = false;
				continue;
			}

			if ( !GlobalNames.Contains( a.Name ) )
			{
				var suggestion = SurfaceSyntax.Suggest( a.Name, GlobalNames );
				Problem( a.Index, $"{name}: [{a.Name}] isn't an attribute of a value the engine binds ({string.Join( ", ", GlobalNames )}){(suggestion is null ? "" : $": did you mean [{suggestion}]?")}" );
				ok = false;
				continue;
			}

			switch ( a.Name )
			{
				case "Engine":
					if ( !Count( a, 1, 1, name ) ) { ok = false; break; }
					if ( SurfaceSyntax.String( a[0] ) is { } open )
					{
						Problem( a.Index, $"{name}: [Engine] names an engine resource (EngineResource.{string.Join( ", EngineResource.", EngineResources.Keys )}); bind \"{open}\" with [Attribute( \"{open}\" )]" );
						ok = false;
						break;
					}

					if ( Enum( a, 0, "EngineResource", [.. EngineResources.Keys], name ) is { } resource ) text.Append( "Attribute( \"" ).Append( EngineResources[resource] ).Append( "\" ); " );
					else ok = false;
					break;
				case "Attribute":
					if ( Count( a, 1, 1, name ) && Text( a, 0, name ) is { } attribute ) text.Append( "Attribute( \"" ).Append( attribute ).Append( "\" ); " );
					else ok = false;
					break;
				case "Srgb":
					text.Append( "SrgbRead( true ); " );
					break;
				case "Specialized":
					text.Append( "SpecializedConstant(); " );
					break;
				case "Sampler":
					if ( !Count( a, 2, 3, name ) || Enum( a, 0, "Filter", Filters, name ) is not { } filter || Enum( a, 1, "Address", Addresses, name ) is not { } address )
					{
						ok = false;
						break;
					}

					text.Append( "Filter( " ).Append( filter.ToUpperInvariant() ).Append( " ); " );
					if ( a.Arguments.Count > 2 && Number( a, 2, name ) is { } anisotropy )
					{
						if ( filter != "Anisotropic" ) Problem( a.Index, $"{name}: [Sampler]'s anisotropy is for Filter.Anisotropic" );
						else if ( anisotropy is < 1 or > 16 ) Problem( a.Index, $"{name}: [Sampler]'s anisotropy is 1 to 16" );
						else text.Append( "MaxAniso( " ).Append( SurfaceSyntax.Format( anisotropy ) ).Append( " ); " );
					}

					var upper = address.ToUpperInvariant();
					text.Append( $"AddressU( {upper} ); AddressV( {upper} ); AddressW( {upper} ); " );
					break;
			}
		}

		if ( initializer is not null )
		{
			if ( SurfaceSyntax.Constant( initializer.Text, type ) is { } values )
			{
				text.Append( values.Length == 1 ? "Default( " : $"Default{values.Length}( " ).AppendJoin( ", ", values.Select( SurfaceSyntax.Format ) ).Append( " ); " );
			}
			else
			{
				Problem( initializer.Index, NotConstant( name, type, initializer.Text ) );
				ok = false;
			}
		}

		return ok ? text.ToString() : null;
	}
}
