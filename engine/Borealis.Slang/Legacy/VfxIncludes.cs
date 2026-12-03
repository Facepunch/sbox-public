using System.Globalization;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// Rewrite VFX descriptor-set slots for Slang and retain global annotations for binding reflection.
/// A single-line <c>SpecializedConstant()</c> declaration gains a second line for its <c>#define</c>.
/// </summary>
internal static partial class VfxIncludes
{
	[GeneratedRegex( @"^[ \t]*ExternalDescriptorSet[ \t]+(\w+)[ \t]+Slot[ \t]+(\d+)[ \t]*;", RegexOptions.Multiline )]
	private static partial Regex ExternalSet();

	// A global's name before its annotations: "Type name [: register( ... )] < ... >;" or "CreateTexture2D( name ) < ... >;"
	[GeneratedRegex( @"(?:\b(?<create>Create\w+)\(\s*(?<call>\w+)\s*\)|\b(?<name>\w+))\s*(?:\[[^\]]*\]\s*)?(?::\s*register\s*\([^)]*\)\s*)?<(?<annotations>[^<>]*)>\s*;" )]
	private static partial Regex Annotated();

	// "Name( argument )", the argument's parentheses balanced however deep (Material.CommonInputs.hlsl's Filter( ( F == 0 ? A : ( ... ) ) ))
	[GeneratedRegex( @"(\w+)\s*\(((?>[^()]+|\((?<depth>)|\)(?<-depth>))*(?(depth)(?!)))\)" )]
	private static partial Regex Entry();

	// "int X < Attribute( "Y" ); Default( 0 ); SpecializedConstant(); >;"
	[GeneratedRegex( @"^(?<lead>[ \t]*)(?<type>int|uint|bool|float)[ \t]+(?<name>\w+)[ \t]*<(?<annotations>[^<>]*SpecializedConstant\(\s*\)[^<>]*)>[ \t]*;", RegexOptions.Multiline )]
	private static partial Regex Specialized();

	static readonly Dictionary<string, int> specializationIds = new( StringComparer.Ordinal );
	static readonly Dictionary<int, string> specializationNames = new();

	/// <summary>First specialization constant id given to <c>SpecializedConstant()</c> globals; lower ids are the shaders' own.</summary>
	public const int FirstSpecializationId = 64;

	/// <summary>Ids <see cref="SpecializationId"/> gives are below this: the ones above are the generated forms' own (0x10001 on).</summary>
	const int SpecializationIdEnd = 0x10000;

	/// <summary>
	/// The specialization constant id of a <c>SpecializedConstant()</c> global: from its name (FNV-1a), so every process and
	/// every build gives it the same; the next free one where another name took it first in this process.
	/// </summary>
	public static int SpecializationId( string name )
	{
		lock ( specializationIds )
		{
			if ( specializationIds.TryGetValue( name, out var id ) ) return id;
			var hash = 2166136261u;
			foreach ( var c in name ) hash = (hash ^ c) * 16777619u;
			const int range = SpecializationIdEnd - FirstSpecializationId;
			id = FirstSpecializationId + (int)(hash % range);
			while ( specializationNames.ContainsKey( id ) ) id = FirstSpecializationId + (id - FirstSpecializationId + 1) % range;
			specializationIds[name] = id;
			specializationNames[id] = name;
			return id;
		}
	}

	/// <summary>
	/// Added to a <c>SpecializedConstant()</c> global's id, the id of its baked switch (as vfx's
	/// <c>SpecializedConstantsBaked</c>, one per global): off, the stage reads the global from its <c>$Globals</c> member
	/// rather than its specialization constant. One each rather than one a stage, since a surface's module and the file that
	/// imports it compile apart and would each declare a shared one.
	/// </summary>
	public const int BakedSwitchOffset = 0x20000;

	/// <summary>The global a specialization constant id was given to, or null.</summary>
	public static string SpecializationName( int id )
	{
		lock ( specializationIds ) return specializationNames.GetValueOrDefault( id );
	}

	/// <summary>
	/// Rewrite one included file's text and add its annotations to <paramref name="annotations"/>, with the annotation macros
	/// <paramref name="macroText"/> defines (the text itself unless given: a module's active lines have no <c>#define</c>s).
	/// </summary>
	public static string Rewrite( string text, Dictionary<string, Annotations> annotations, string macroText = null )
	{
		text = SlangHeaders.Replace( text );
		text = ExternalSet().Replace( text, m => $"#define {m.Groups[1].Value} {3 + int.Parse( m.Groups[2].Value, CultureInfo.InvariantCulture )}" );

		// SpecializedConstant() globals are specialization constants, as vfx compiles them: the pipeline is made per value. Each also
		// stays a constant buffer member under its own name, as vfx keeps one for pipelines made before the value is known, so
		// the constants after it sit where the shader's compiled layout has them. Uses after the declaration read the constant
		// where the global's baked switch (BakedSwitchOffset) says the pipeline holds the value (every specialised pipeline),
		// else the member: the generic form a draw uses while its specialised pipeline is made. Unlike vfx's switch it's on
		// unless a pipeline says otherwise, so a pipeline made without it is specialised
		text = Specialized().Replace( text, m =>
		{
			var name = m.Groups["name"].Value;
			var type = m.Groups["type"].Value;
			var parsed = Parse( m.Groups["annotations"].Value ) ?? new Annotations();
			parsed.Specialized = true;
			annotations[name] = parsed;
			var value = parsed.Default is { Length: > 0 } d ? d[0] : 0;
			var literal = type switch
			{
				"bool" => value != 0 ? "true" : "false",
				"float" => value.ToString( "R", CultureInfo.InvariantCulture ),
				"uint" => ((uint)Math.Max( value, 0 )).ToString( CultureInfo.InvariantCulture ),
				_ => ((int)value).ToString( CultureInfo.InvariantCulture ),
			};
			var id = SpecializationId( name );
			return $"{m.Groups["lead"].Value}{type} {name}; [vk::constant_id( {id} )] const {type} {name}__Spec = {literal}; [vk::constant_id( {id + BakedSwitchOffset} )] const bool {name}__Baked = true;\n"
				+ $"#define {name} ( {name}__Baked ? {name}__Spec : {name} )";
		} );

		var macros = AnnotationMacros( macroText ?? text );
		foreach ( Match m in Annotated().Matches( text ) )
		{
			var name = m.Groups["call"].Success ? m.Groups["call"].Value : m.Groups["name"].Value;
			var parsed = Parse( ExpandMacros( m.Groups["annotations"].Value, macros ) );
			if ( parsed is null ) continue;
			annotations[name] = parsed;

			// CreateTexture2D( name ) declares name_sampler beside the texture, whose state the texture's annotations give
			if ( m.Groups["create"].Success && !m.Groups["create"].Value.EndsWith( "WithoutSampler", StringComparison.Ordinal ) ) annotations[name + "_sampler"] = parsed;
		}

		return text;
	}

	// "#define SRGB SrgbRead( true )", "#define Address( a ) AddressU( a ); AddressV( a ); AddressW( a )"
	[GeneratedRegex( @"^[ \t]*#[ \t]*define[ \t]+(?<name>\w+)(?:\((?<arg>[ \t\w]*)\))?[ \t]+(?<body>[^\n]*?)[ \t]*$", RegexOptions.Multiline )]
	private static partial Regex Define();

	static readonly HashSet<string> annotationKeys = ["Attribute", "Default", "Default1", "Default2", "Default3", "Default4", "SrgbRead", "Filter", "AddressU", "AddressV", "AddressW", "MaxAniso", "ComparisonFunc"];

	/// <summary>
	/// The file's macros that stand for annotations (a shader's own shorthand, such as <c>SRGB</c> or <c>Address( CLAMP )</c>,
	/// which vfx's preprocessor expands before it reads them): bodies made of annotations alone, by name.
	/// </summary>
	static Dictionary<string, (string Argument, string Body)> AnnotationMacros( string text )
	{
		var macros = new Dictionary<string, (string, string)>( StringComparer.Ordinal );
		if ( !text.Contains( "#define", StringComparison.Ordinal ) ) return macros;
		foreach ( Match m in Define().Matches( text ) )
		{
			var body = m.Groups["body"].Value;
			if ( body.Contains( '=' ) || body.Contains( '#' ) || annotationKeys.Contains( m.Groups["name"].Value ) ) continue;
			var entries = Entry().Matches( body );
			if ( entries.Count == 0 || entries.Any( e => !annotationKeys.Contains( e.Groups[1].Value ) ) ) continue;
			macros[m.Groups["name"].Value] = (m.Groups["arg"].Success ? m.Groups["arg"].Value.Trim() : null, body);
		}

		return macros;
	}

	/// <summary>An annotation block with the annotation macros in it expanded.</summary>
	static string ExpandMacros( string block, Dictionary<string, (string Argument, string Body)> macros )
	{
		if ( macros.Count == 0 ) return block;
		foreach ( var (name, (argument, body)) in macros )
		{
			if ( !block.Contains( name, StringComparison.Ordinal ) ) continue;
			block = argument is null
				? Regex.Replace( block, $@"\b{name}\b(?!\s*\()", body )
				: Regex.Replace( block, $@"\b{name}\s*\(([^()]*)\)", m => argument.Length == 0 ? body : Regex.Replace( body, $@"\b{argument}\b", m.Groups[1].Value.Trim() ) );
		}

		return block;
	}

	/// <summary>One annotation block; null when it says nothing reflection needs.</summary>
	internal static Annotations Parse( string block )
	{
		var result = new Annotations();
		var any = false;
		foreach ( Match entry in Entry().Matches( block ) )
		{
			var key = entry.Groups[1].Value;
			var argument = entry.Groups[2].Value.Trim();
			switch ( key )
			{
				case "Attribute":
					result.Attribute = argument.Trim( '"', ' ' );
					any = true;
					break;
				case "Default" or "Default1" or "Default2" or "Default3" or "Default4":
					result.Default = Floats( argument );
					any = true;
					break;
				case "SrgbRead":
					result.SrgbRead = argument.Equals( "true", StringComparison.OrdinalIgnoreCase ) || argument == "1";
					any = true;
					break;
				case "Filter":
					result.Filter = argument;
					any = true;
					break;
				case "AddressU":
					result.AddressU = argument;
					any = true;
					break;
				case "AddressV":
					result.AddressV = argument;
					any = true;
					break;
				case "AddressW":
					result.AddressW = argument;
					any = true;
					break;
				case "MaxAniso":
					result.MaxAniso = int.TryParse( argument, CultureInfo.InvariantCulture, out var aniso ) ? aniso : 0;
					any = true;
					break;
				case "ComparisonFunc":
					result.Comparison = argument;
					any = true;
					break;
				case "SpecializedConstant":
					result.Specialized = true;
					any = true;
					break;
				case "Source":
					result.Source = argument;
					any = true;
					break;
				case "SourceArg":
					result.SourceArg = argument;
					any = true;
					break;
			}
		}

		return any ? result : null;
	}

	static float[] Floats( string text )
	{
		var values = new List<float>();
		foreach ( var part in text.Split( ',' ) )
		{
			var s = part.Trim().TrimEnd( 'f', 'F' );
			if ( s.Equals( "true", StringComparison.OrdinalIgnoreCase ) ) values.Add( 1 );
			else if ( s.Equals( "false", StringComparison.OrdinalIgnoreCase ) ) values.Add( 0 );
			else if ( float.TryParse( s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v ) ) values.Add( v );
			else values.Add( 0 );
		}

		return [.. values];
	}
}

/// <summary>What a global's vfx annotations say: the attribute it's bound from, its default, and sampler state.</summary>
public sealed class Annotations
{
	/// <summary>The render attribute it's bound from (<c>Attribute( "X" )</c>); null for none.</summary>
	public string Attribute { get; set; }

	/// <summary>Its default value (<c>Default</c> to <c>Default4</c>); null for none.</summary>
	public float[] Default { get; set; }

	/// <summary><c>SrgbRead( true )</c>.</summary>
	public bool SrgbRead { get; set; }

	/// <summary>Sampler state (<c>Filter</c>, <c>AddressU/V/W</c>, <c>MaxAniso</c>, <c>ComparisonFunc</c>), as written.</summary>
	public string Filter { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressU { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressV { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string AddressW { get; set; }

	/// <inheritdoc cref="Filter"/>
	public int MaxAniso { get; set; }

	/// <inheritdoc cref="Filter"/>
	public string Comparison { get; set; }

	/// <summary><c>SpecializedConstant()</c>: vfx makes it a specialization constant; here it stays a constant.</summary>
	public bool Specialized { get; set; }

	/// <summary>A value the engine computes per draw (<c>Source( Viewport )</c>, <c>Source( InvTextureDim )</c>), as written; null for none.</summary>
	public string Source { get; set; }

	/// <summary>The variable a texture-derived <see cref="Source"/> reads (<c>SourceArg( g_tColor )</c>); null for none.</summary>
	public string SourceArg { get; set; }
}
