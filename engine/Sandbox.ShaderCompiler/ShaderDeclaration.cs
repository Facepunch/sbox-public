using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>What a Slang <c>.shader</c> module is, by what it declares.</summary>
public enum ShaderModuleKind
{
	/// <summary>None of the below: a module others import, or not shader source the compiler takes.</summary>
	None,

	/// <summary>A struct implementing <c>ISurface</c>: the engine owns the entry points.</summary>
	Surface,

	/// <summary><c>[shader( ... )]</c> entry points of its own (<c>MainVs</c>, <c>MainPs</c>), and at most one <c>[Material]</c> struct.</summary>
	Raw,

	/// <summary>A pass or standalone module: it includes <c>sbox/pass.slangh</c>.</summary>
	Pass,
}

/// <summary>
/// The hooks a surface's struct declares, as the compiler found them on its type (<see cref="CompiledShader.Hooks"/>), and
/// what follows from them for the passes.
/// </summary>
[Flags]
public enum SurfaceHooks
{
	/// <summary>Only <c>Evaluate</c>: the engine's vertex stage, lighting and passes.</summary>
	None = 0,

	/// <summary>Its own interpolants (<c>typealias Varyings</c>).</summary>
	Varyings = 1 << 0,

	/// <summary>Its vertex stage moves vertices (<c>Displace</c>, or a <c>Vertex</c> that moves them): no positions-only depth.</summary>
	Displaces = 1 << 1,

	/// <summary><c>Light</c>: a term per light, in the light loop.</summary>
	Light = 1 << 2,

	/// <summary><c>SunLight</c>: a term for the sun, outside the light loop.</summary>
	SunLight = 1 << 3,

	/// <summary><c>Composite</c>: works on the lit colour.</summary>
	Composite = 1 << 4,

	/// <summary><c>Vertex</c>: works on the vertex in world space.</summary>
	Vertex = 1 << 5,

	/// <summary><c>ShadeLayers</c>: lights its own layers in forward.</summary>
	ShadeLayers = 1 << 6,

	/// <summary><c>BuildVertex</c>: owns its vertex stage and places its vertices.</summary>
	VertexStage = 1 << 7,

	/// <summary><c>Shade</c>: shades itself whole in forward.</summary>
	Shade = 1 << 8,

	/// <summary><c>ShadowOpacity</c>: a dithered depth pass of its own.</summary>
	ShadowOpacity = 1 << 9,

	/// <summary><c>Displace</c>: moves vertices in object space.</summary>
	Displace = 1 << 10,
}

/// <summary>
/// A surface struct (or a raw module's <c>[Material]</c> parameter record) as declared: its name, its attributes
/// translated to what the material compiler reads, its fields' attributes, and what they ask of the passes.
/// </summary>
public sealed class MaterialDeclaration
{
	/// <summary>The struct's name.</summary>
	public string Name { get; init; }

	/// <summary>Whether it's a surface (false: a raw module's <c>[Material]</c>).</summary>
	public bool IsSurface { get; init; }


	/// <summary>The interfaces after its colon, as written.</summary>
	public IReadOnlyList<string> Interfaces { get; init; } = [];

	/// <summary>The line its declaration starts on, from 1.</summary>
	public int Line { get; init; }

	/// <summary>The struct's attributes, translated (<see cref="SurfaceVocabulary"/>).</summary>
	public IReadOnlyList<SurfaceAttribute> Attributes { get; init; } = [];

	/// <summary>Each field's attributes, translated, by field name.</summary>
	public IReadOnlyDictionary<string, IReadOnlyList<SurfaceAttribute>> FieldAttributes { get; init; } = new Dictionary<string, IReadOnlyList<SurfaceAttribute>>();

	/// <summary>Each material field's initializer as written (its default), by field name; fields without one aren't in it.</summary>
	public IReadOnlyDictionary<string, string> FieldInitializers { get; init; } = new Dictionary<string, string>();

	/// <summary>The lighting capabilities' defines before the engine's includes (<c>[Subsurface( ... )]</c>, <c>[DiffuseTwoSided]</c>, ...).</summary>
	public IReadOnlyList<(string Name, string Value)> LightingDefines { get; init; } = [];

	/// <summary><c>[ClipDistances( n )]</c>: how many clip distances BuildVertex writes, 0 without one.</summary>
	public int ClipDistances { get; init; }

	/// <summary>Whether its <c>Evaluate</c> sets the output unlit outright (<c>o.Unlit = true;</c> in its body, not behind a branch): drawn as its colour.</summary>
	public bool Unlit { get; init; }

	/// <summary>Its <c>typealias Varyings = X;</c>: X, or null without one.</summary>
	public string VaryingsType { get; init; }

	/// <summary>Whether it names its vertex input (<c>typealias VertexInput = X;</c>), as a surface that builds its vertices does.</summary>
	public bool NamesVertexInput { get; init; }

	/// <summary>The methods it declares, by name.</summary>
	public IReadOnlyList<string> Methods { get; init; } = [];

	/// <summary>Where its declaration starts in the text (its attribute lists come before).</summary>
	internal int HeadIndex { get; init; }

	/// <summary>Where its body's braces are.</summary>
	internal int Open { get; init; }

	internal int Close { get; init; }

	/// <summary>Its attribute lists, which Slang doesn't see.</summary>
	internal IReadOnlyList<WrittenAttributeList> Lists { get; init; } = [];

	/// <summary>Its body's members.</summary>
	internal IReadOnlyList<WrittenMember> Members { get; init; } = [];

	/// <summary>
	/// Its fields of a layer struct's type (<c>BlendLayer B;</c>), by field name: each member is a material field of its
	/// own, named for the member and the field (<c>ColorB</c>).
	/// </summary>
	public IReadOnlyDictionary<string, MaterialLayer> Layers { get; init; } = new Dictionary<string, MaterialLayer>();

	/// <summary>The layer structs its fields are instances of, which the rewrite treats as it does the struct's own fields.</summary>
	internal IReadOnlyList<LayerStruct> LayerStructs { get; init; } = [];

	/// <summary>Whether it names the interface <paramref name="name"/>.</summary>
	public bool Implements( string name ) => Interfaces.Contains( name );
}

/// <summary>
/// A surface's field of a layer struct's type (<c>[Group( "Material B", 10 )] BlendLayer B;</c>): the struct, and each of
/// its members as the material field it makes (<c>Color</c> as <c>ColorB</c>), hidden where the field's <c>[Hide]</c>
/// names it.
/// </summary>
public sealed record MaterialLayer( string Field, string Struct, IReadOnlyList<MaterialLayerMember> Members );

/// <summary>A layer struct's member in one instance: its name in the struct and the material field it makes.</summary>
public sealed record MaterialLayerMember( string Member, string Name, bool Hidden );

/// <summary>A struct of the module a surface's fields are instances of: where its body is and its members.</summary>
internal sealed record LayerStruct( string Name, int HeadIndex, int Open, int Close, IReadOnlyList<WrittenMember> Members );

/// <summary>
/// A Slang module's declarations, read once from its text: what kind of module it is, its surface or
/// <c>[Material]</c> struct and their attributes in the typed vocabulary (<see cref="SurfaceVocabulary"/>), its raw entry
/// points, the surface contract level it imports, and the text Slang compiles for it (<see cref="Source"/>). The compiler,
/// the editor's shader discovery and the typed classes' descriptions all read a module through this, so they agree on what
/// the author wrote. Comments and strings don't count: a comment naming <c>sbox/pass.slangh</c> or <c>: ISurface</c>
/// declares nothing.
/// </summary>
public sealed partial class ShaderDeclaration
{
	/// <summary>The text as written.</summary>
	public string Text { get; }

	/// <summary>What kind of module it is.</summary>
	public ShaderModuleKind Kind { get; }

	/// <summary>Its surface and <c>[Material]</c> structs, in order.</summary>
	public IReadOnlyList<MaterialDeclaration> Materials { get; }

	/// <summary>Its one surface or <c>[Material]</c> struct, or null with none or several.</summary>
	public MaterialDeclaration Material => Materials.Count == 1 ? Materials[0] : null;

	/// <summary>Its <c>[shader( "stage" )]</c> entry points, as (stage, name).</summary>
	public IReadOnlyList<(string Stage, string Name)> Entries { get; }

	/// <summary>
	/// The surface contract level its <c>import sbox.surface.vN;</c> states (<see cref="ShaderApi.SurfaceLevels"/>), or null
	/// without one.
	/// </summary>
	public int? ContractLevel { get; }

	/// <summary>
	/// What's wrong with its declarations, each <c>(line): error: message</c>; empty when nothing is. Uses of the engine-internal
	/// material vocabulary are among them unless the module is generated (<see cref="Generated"/>); <see cref="Check"/> leaves
	/// them out for the engine's own shaders too.
	/// </summary>
	public IReadOnlyList<string> Problems { get; }

	/// <summary>
	/// Whether a converter or ShaderGraph wrote it (<see cref="ShaderApi.IsGeneratedSurface"/>): the engine-internal material
	/// vocabulary is its to use.
	/// </summary>
	public bool Generated { get; }

	/// <summary>Its problems other than uses of the engine-internal material vocabulary, which the engine's own shaders may make.</summary>
	readonly IReadOnlyList<string> ownProblems;

	/// <summary>Whether it declares a surface or <c>[Material]</c> struct.</summary>
	public bool HasMaterial => Materials.Count > 0;

	/// <summary>The module's own globals the engine binds (<c>[Attribute( "X" )] float Y;</c>), with their attribute lists.</summary>
	internal IReadOnlyList<WrittenMember> EngineGlobals { get; }

	/// <summary>The vfx annotations of each value the engine binds (a module global, or a struct's field made one), by where it starts.</summary>
	internal IReadOnlyDictionary<int, string> Annotated { get; }

	string source;

	/// <summary>
	/// The text Slang compiles: the structs' attribute lists blanked, their fields rewritten (<see cref="MaterialSource"/>),
	/// lines kept. Made on first use.
	/// </summary>
	public string Source => source ??= MaterialSource.Rewrite( this );

	/// <summary>The text with its comments blanked to spaces (newlines kept), so positions and lines match <see cref="Text"/>.</summary>
	internal string Code { get; }

	/// <summary><see cref="Code"/> with string literals' contents blanked too (quotes kept): where declarations can be.</summary>
	internal string Bare { get; }

	ShaderDeclaration( string text )
	{
		Text = text ?? "";
		(Code, Bare) = Masked( Text );
		var problems = new List<string>();
		var legacyUses = new List<string>();
		var imports = ShaderApi.References( Code ).Where( r => r.Import ).Select( r => r.Name ).ToList();
		foreach ( var name in imports )
		{
			if ( ShaderApi.SurfaceLevelOf( name ) is { } level ) ContractLevel ??= level;
		}

		var members = SurfaceSyntax.Members( Text, Bare, 0, Bare.Length );
		var materials = new List<MaterialDeclaration>();
		var globals = new List<WrittenMember>();
		var implementsSurface = false;
		var converted = ShaderApi.IsConvertedSurface( Text );
		var annotated = new Dictionary<int, string>();
		var moduleVocabulary = new SurfaceVocabulary( Text, "module", legacyUses, [], problems );

		// The module's other structs, which a surface's fields may be instances of (layer structs)
		var structs = new Dictionary<string, LayerStruct>( StringComparer.Ordinal );
		foreach ( var member in members )
		{
			if ( !member.HasBody || member.Attributes.Any( a => a.Name == "Material" ) ) continue;
			var open = Bare.IndexOf( '{', member.Start );
			if ( open < 0 || open >= member.End || StructHead().Match( Bare[member.Start..open] ) is not { Success: true } head || ConformsToSurface( head ) ) continue;
			var structName = head.Groups["name"].Value;
			structs.TryAdd( structName, new LayerStruct( structName, member.Start, open, member.End - 1, SurfaceSyntax.Members( Text, Bare, open + 1, member.End - 1 ) ) );
		}

		foreach ( var member in members )
		{
			if ( !member.HasBody )
			{
				if ( member.Field is not null && member.Attributes.Any( SurfaceVocabulary.BindsGlobal ) )
				{
					globals.Add( member );
					annotated[member.Start] = moduleVocabulary.Annotations( member.Field.Value.Name, member.Attributes, member.Field.Value.Type, member.Initializer ) ?? "";
				}

				continue;
			}

			var open = Bare.IndexOf( '{', member.Start );
			if ( open < 0 || open >= member.End || StructHead().Match( Bare[member.Start..open] ) is not { Success: true } head ) continue;
			var bases = head.Groups["bases"].Success ? head.Groups["bases"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) : [];
			var written = member.Attributes.ToList();
			// A surface is the struct that conforms to ISurface (or names an interface that contract replaced); a raw module's
			// parameter record is marked [Material]
			var surface = ConformsToSurface( head );
			var raw = written.Any( a => a.Name == "Material" );
			var name = head.Groups["name"].Value;
			implementsSurface |= bases.Contains( "ISurface" );
			if ( !surface && !raw ) continue;

			var close = member.End - 1;
			var bodyMembers = SurfaceSyntax.Members( Text, Bare, open + 1, close );
			var body = Bare[(open + 1)..close];
			var fields = bodyMembers.Where( m => m.Field is not null ).ToList();
			var (effective, layers, layerStructs) = Effective( fields, structs, name, legacyUses, problems );
			var fieldNames = effective.Select( f => f.Name ).ToHashSet( StringComparer.Ordinal );
			var vocabulary = new SurfaceVocabulary( Text, name, legacyUses, fieldNames, problems );
			var varyings = VaryingsAlias().Match( body ) is { Success: true } alias ? alias.Groups["type"].Value : null;
			var namesVertexInput = VertexInputAlias().IsMatch( body );
			var (structAttributes, defines, clip) = vocabulary.Struct( written, namesVertexInput, surface );

			// The inputs the struct declares (Input( Inputs.X, ... ) on any field), which channels may read
			var inputs = new HashSet<string>( StringComparer.Ordinal );
			foreach ( var f in effective )
			{
				foreach ( var a in f.Written.Where( a => a.Name is "Input" or "InputKey" ) )
				{
					if ( SurfaceSyntax.Member( a[0], "Inputs" ) is { } input ) inputs.Add( input );
				}
			}

			var fieldAttributes = new Dictionary<string, IReadOnlyList<SurfaceAttribute>>( StringComparer.Ordinal );
			var initializers = new Dictionary<string, string>( StringComparer.Ordinal );
			foreach ( var f in effective )
			{
				if ( f.Member.Attributes.Any( SurfaceVocabulary.BindsGlobal ) )
				{
					if ( f.Layer is not null ) problems.Add( $"({LineAt( Text, f.Member.Start )}): error: {name}.{f.Name}: a layer struct's member is a material field, not a value the engine binds" );
					else annotated[f.Member.Start] = vocabulary.Annotations( $"{name}.{f.Name}", f.Written, f.Type, f.Member.Initializer ) ?? "";
					continue;
				}

				if ( f.Member.Initializer is { } initializer ) initializers[f.Name] = initializer.Text;
				var translated = vocabulary.Field( f.Name, f.Type, f.Written, inputs, f.Member.Initializer, f.Layer );
				if ( f.Type == "Rma" ) translated.Add( new SurfaceAttribute( "Packed", ["Rma"] ) );
				if ( f.Layer is not null ) translated.Add( new SurfaceAttribute( "Layer", [f.Layer, f.MemberName] ) );
				if ( f.Hidden ) translated.Add( new SurfaceAttribute( "Hidden", [] ) );
				fieldAttributes[f.Name] = translated;
			}

			// What a surface (not a converted module, whose declarations stay as written) doesn't write: a texture's colour
			// space follows its recipe, and the struct's lighting and shadow attributes follow what it is
			var methods = bodyMembers.Where( m => m.Method is not null ).ToList();
			var unlit = surface && SetsUnlit( methods );
			if ( surface && !converted )
			{
				SurfaceAttribute Declared( string input ) => fieldAttributes.Values.SelectMany( a => a ).FirstOrDefault( a => a.Name is "Input" or "InputWith" && a[0] == input );
				foreach ( var f in effective )
				{
					if ( !fieldAttributes.TryGetValue( f.Name, out var attributes ) || attributes.Any( a => a.Name == "Srgb" ) ) continue;
					if ( SurfaceDeclarations.RecipeSrgb( f.Name, attributes, Declared ) == true ) ((List<SurfaceAttribute>)attributes).Add( new SurfaceAttribute( "Srgb", [] ) );
				}

				structAttributes = Inferred( structAttributes, methods, unlit );
			}

			structAttributes = VertexPaint( structAttributes, fieldAttributes, effective, name, LineAt( Text, member.Start ), problems );

			var line = LineAt( Text, member.Start );
			if ( surface && raw ) problems.Add( $"({line}): error: {name}: a surface (a struct implementing ISurface) isn't a raw module's [Material] parameter record too" );
			if ( surface && !bases.Contains( "ISurface" ) )
			{
				var removed = bases.First( RemovedInterfaces.ContainsKey );
				problems.Add( $"({line}): error: {name}: {removed} is gone: {RemovedInterfaces[removed]}; a surface implements ISurface" );
			}
			else if ( surface )
			{
				foreach ( var b in bases.Where( RemovedInterfaces.ContainsKey ) ) problems.Add( $"({line}): error: {name}: {b} is gone: {RemovedInterfaces[b]}" );
			}

			if ( clip > 0 && surface && !namesVertexInput ) problems.Add( $"({line}): error: {name}: [ClipDistances( n )] is for a surface that builds its vertices (BuildVertex, with typealias VertexInput)" );
			var opacity = fieldAttributes.Where( f => f.Value.Any( a => a.Name == "Opacity" ) ).Select( f => f.Key ).ToList();
			if ( opacity.Count > 1 ) problems.Add( $"({line}): error: {name}: [Opacity] marks the one texture alpha to coverage compensates mips by; {string.Join( " and ", opacity )} all have it (Evaluate's o.Opacity is the coverage itself)" );
			foreach ( var f in effective )
			{
				if ( opacity.Contains( f.Name ) && f.Type is not ("Texture2D" or "Rma") ) problems.Add( $"({LineAt( Text, f.Member.Start )}): error: {name}.{f.Name}: [Opacity] is for a Texture2D field, not a {f.Type}" );
			}

			materials.Add( new MaterialDeclaration
			{
				Name = name,
				IsSurface = surface,
				Interfaces = bases,
				Line = line,
				Attributes = structAttributes,
				FieldAttributes = fieldAttributes,
				FieldInitializers = initializers,
				LightingDefines = defines,
				ClipDistances = clip,
				Unlit = unlit,
				VaryingsType = varyings,
				NamesVertexInput = namesVertexInput,
				Methods = [.. methods.Select( m => m.Method )],
				HeadIndex = member.Start,
				Open = open,
				Close = close,
				Lists = member.Lists,
				Members = bodyMembers,
				Layers = layers,
				LayerStructs = layerStructs,
			} );
		}

		Materials = materials;
		EngineGlobals = globals;
		Annotated = annotated;
		Entries = [.. Declared( EntryPoint() ).Select( m => (m.Groups["stage"].Value, m.Groups["name"].Value) )];
		var surfaces = materials.Count( m => m.IsSurface );
		Kind = PassInclude().IsMatch( Code ) || PassSyntax.KindOf( Text ) is not null ? ShaderModuleKind.Pass
			: RawEntry().IsMatch( Bare ) ? ShaderModuleKind.Raw
			: materials.Count > 0 || (implementsSurface && imports.Any( i => i.StartsWith( "sbox.surface", StringComparison.Ordinal ) )) ? ShaderModuleKind.Surface
			: ShaderModuleKind.None;

		if ( Kind == ShaderModuleKind.Surface )
		{
			if ( materials.Count == 0 ) problems.Add( "(1): error: Expected one struct implementing ISurface in this module" );
			else if ( surfaces == 0 ) problems.Add( $"({materials[0].Line}): error: {materials[0].Name}: a surface is a struct implementing ISurface ([Material] is a raw module's parameter record)" );
			else if ( surfaces > 1 ) problems.Add( $"({materials.First( m => m.IsSurface ).Line}): error: Expected one struct implementing ISurface in this module; this one declares {surfaces}: {string.Join( ", ", materials.Where( m => m.IsSurface ).Select( m => m.Name ) )}" );

			if ( surfaces > 0 && ContractLevel is null )
			{
				var named = imports.FirstOrDefault( i => i.StartsWith( "sbox.surface.v", StringComparison.Ordinal ) );
				problems.Add( named is not null
					? $"(1): error: {named}: this engine's surface contract levels are {string.Join( ", ", ShaderApi.SurfaceLevels.Select( l => $"sbox.surface.v{l}" ) )}"
					: $"(1): error: a surface states the contract it's written against: import sbox.surface.v{ShaderApi.Level};{(imports.Contains( "sbox.surface" ) ? " (not sbox.surface)" : "")}" );
			}
		}

		Generated = ShaderApi.IsGeneratedSurface( Text );
		ownProblems = problems;
		Problems = Generated || legacyUses.Count == 0 ? problems : [.. problems, .. legacyUses.Distinct()];
	}

	/// <summary>A material field as the declaration reads it: a struct's own field, or a layer struct's member in one instance.</summary>
	sealed record EffectiveField( WrittenMember Member, string Type, string Name, List<WrittenAttribute> Written, string Layer = null, string MemberName = null, bool Hidden = false );

	/// <summary>
	/// The struct's fields with each instance of a layer struct (<c>[Group( "Material B", 10 )] BlendLayer B;</c>) in place of
	/// its members: each member a field named for it and the instance (<c>ColorB</c>), its <c>Inputs.X</c>, <c>[Source]</c>
	/// and <c>[ParameterKey]</c> carrying the instance's name too (<c>Inputs.ColorB</c>, <c>g_flTintColorB</c>), and the
	/// instance's <c>[Group]</c>, <c>[Subgroup]</c>, <c>[When]</c> and <c>[ShowIf]</c> unless it writes its own. A value
	/// member takes the instance's <c>[When]</c> as its <c>[ShowIf]</c>: a parameter exists either way, shown when it holds.
	/// </summary>
	(List<EffectiveField> Fields, Dictionary<string, MaterialLayer> Layers, List<LayerStruct> Structs) Effective( List<WrittenMember> fields, Dictionary<string, LayerStruct> structs, string type, List<string> legacyUses, List<string> problems )
	{
		var effective = new List<EffectiveField>();
		var layers = new Dictionary<string, MaterialLayer>( StringComparer.Ordinal );
		var used = new List<LayerStruct>();
		var names = fields.Select( f => f.Field.Value.Name ).ToHashSet( StringComparer.Ordinal );
		foreach ( var f in fields )
		{
			var (fieldType, fieldName, _, _, _, _) = f.Field.Value;
			if ( f.Attributes.Any( SurfaceVocabulary.BindsGlobal ) || !structs.TryGetValue( fieldType, out var layer ) )
			{
				effective.Add( new EffectiveField( f, fieldType, fieldName, [.. f.Attributes] ) );
				continue;
			}

			if ( !used.Contains( layer ) ) used.Add( layer );
			var members = layer.Members.Where( m => m.Field is not null ).ToList();
			var memberNames = members.Select( m => m.Field.Value.Name ).ToList();
			var vocabulary = new SurfaceVocabulary( Text, type, legacyUses, names, problems );
			var (inherited, hidden, given) = vocabulary.Instance( fieldName, [.. f.Attributes], memberNames );
			var made = new List<MaterialLayerMember>();
			foreach ( var m in members )
			{
				var (memberType, memberName, _, _, _, _) = m.Field.Value;
				var flat = memberName + fieldName;
				if ( !names.Add( flat ) ) problems.Add( $"({LineAt( Text, f.Start )}): error: {type}.{fieldName}: its member {memberName} makes the field {flat}, which {type} already has" );
				var own = m.Attributes.Select( a => Suffixed( a, fieldName ) ).ToList();
				var isTexture = memberType is "Texture2D" or "TextureCube" or "Rma" || memberType.StartsWith( "Texture", StringComparison.Ordinal );
				var combined = new List<WrittenAttribute>();
				foreach ( var a in inherited )
				{
					var name = a.Name == "When" && !isTexture ? "ShowIf" : a.Name;
					if ( own.Any( o => o.Name == name ) || combined.Any( c => c.Name == name ) ) continue;
					combined.Add( a.Name == name ? a : a with { Name = name } );
				}

				combined.AddRange( given.TryGetValue( memberName, out var extra ) ? own.Where( o => !extra.Any( e => e.Name == "Source" ) || o.Name != "Source" ).Concat( extra ) : own );
				effective.Add( new EffectiveField( m, memberType, flat, combined, fieldName, memberName, hidden.Contains( memberName ) ) );
				made.Add( new MaterialLayerMember( memberName, flat, hidden.Contains( memberName ) ) );
			}

			layers[fieldName] = new MaterialLayer( fieldName, layer.Name, made );
		}

		return (effective, layers, used);
	}

	/// <summary>A layer struct member's attribute with the instance's name after each input and key it names.</summary>
	static WrittenAttribute Suffixed( WrittenAttribute a, string instance )
	{
		var arguments = new List<string>( a.Arguments.Count );
		for ( int i = 0; i < a.Arguments.Count; i++ )
		{
			var argument = a.Arguments[i];
			if ( SurfaceSyntax.Member( argument, "Inputs" ) is { } input ) argument = $"Inputs.{input}{instance}";
			else if ( (a.Name is "Source" or "ParameterKey" || (a.Name == "InputKey" && i == 1)) && SurfaceSyntax.String( argument ) is { } key ) argument = $"\"{key}{instance}\"";
			arguments.Add( argument );
		}

		return a with { Arguments = arguments };
	}

	/// <summary>
	/// The struct's attributes with those it doesn't write and what it is implies: <c>NeedsLightProbe</c> for a lit surface
	/// that leaves its lighting to the engine (a <c>Shade</c> hook lights itself, and says whether it reads the probe),
	/// and <c>ShadowFastPath</c> (its depth drawn by the shared positions-only material) for one that is opaque and tests no
	/// alpha as declared (a material that turns either on with a field leaves the fast path at run time), keeps the mesh's
	/// vertices (no <c>Displace</c> or <c>BuildVertex</c>, nor a <c>Vertex</c> that moves them), writes depth unbiased and
	/// has no <c>ShadowOpacity</c>. A flag the struct sets itself (<c>[ShaderFlag]</c>, <c>[ShaderFlagIf]</c>, ...)
	/// stands instead; the generated block also leaves out one its compatibility declares.
	/// </summary>
	List<SurfaceAttribute> Inferred( List<SurfaceAttribute> attributes, List<WrittenMember> methods, bool unlit )
	{
		bool Written( string name ) => attributes.Any( a => a.Name is "Attribute" or "AttributeIf" or "AttributeOf" or "AttributeExpression" && a[0] == name );
		var result = new List<SurfaceAttribute>( attributes );
		if ( !unlit && !methods.Any( m => m.Method == "Shade" ) && !Written( "NeedsLightProbe" ) ) result.Insert( 0, new SurfaceAttribute( "Inferred", ["NeedsLightProbe"] ) );

		var opaque = !attributes.Any( a => a.Name is "Translucent" or "AlphaTest" or "NoDepthWrite" or "DepthBias" || (a.Name == "Blend" && a[0] != "None") );
		var keepsVertices = !methods.Any( m => m.Method is "Displace" or "BuildVertex" or "ShadowOpacity" ) && !methods.Any( MovesVertex );
		if ( opaque && keepsVertices && !Written( "ShadowFastPath" ) ) result.Add( new SurfaceAttribute( "Inferred", ["ShadowFastPath"] ) );
		return result;
	}

	/// <summary>
	/// Whether <c>Evaluate</c> sets its output unlit outright: <c>o.Unlit = true;</c> in its body, outside any block, and no
	/// other value to <c>Unlit</c>. One set behind a branch, or from a field, is lit as far as the declaration knows.
	/// </summary>
	bool SetsUnlit( List<WrittenMember> methods )
	{
		if ( methods.FirstOrDefault( m => m.Method == "Evaluate" ) is not { } evaluate ) return false;
		var text = Bare[evaluate.Start..evaluate.End];
		var open = text.IndexOf( '(' );
		var close = open < 0 ? -1 : text.IndexOf( ')', open + 1 );
		var start = close < 0 ? -1 : text.IndexOf( '{', close );
		if ( start < 0 || Regex.Match( text[(open + 1)..close].Split( ',' )[^1].Trim(), @"(\w+)$" ) is not { Success: true } output ) return false;
		var body = text[(start + 1)..];
		var sets = Regex.Matches( body, $@"\b{output.Groups[1].Value}\s*\.\s*Unlit\s*=(?!=)\s*([^;]*);" );
		if ( sets.Count == 0 || sets.Any( s => s.Groups[1].Value.Trim() != "true" ) ) return false;
		var first = body[..sets[0].Index];
		return first.Count( c => c == '{' ) == first.Count( c => c == '}' );
	}

	/// <summary>Whether a <c>Vertex( inout WorldVertexInput v, ... )</c> hook assigns to its vertex (<c>v.Position += ...</c>).</summary>
	bool MovesVertex( WrittenMember method )
	{
		if ( method.Method != "Vertex" ) return false;
		var text = Bare[method.Start..method.End];
		var open = text.IndexOf( '(' );
		var close = text.IndexOf( ')', open + 1 );
		if ( open < 0 || close < 0 ) return true;
		var first = text[(open + 1)..close].Split( ',' )[0].Trim();
		if ( Regex.Match( first, @"(\w+)$" ) is not { Success: true } parameter ) return true;
		var body = text[(text.IndexOf( '{', close ) + 1)..];
		return Regex.IsMatch( body, $@"\b{parameter.Groups[1].Value}\b(\s*\.\s*\w+|\s*\[[^\]]*\])*\s*([-+*/%&|^]|<<|>>)?=(?!=)" );
	}

	/// <summary>
	/// <c>[VertexPaint( Field )]</c> as the attributes the vertex paint tool reads: one per layer count past the first that
	/// <c>Field</c>'s range allows (<c>VertexPaintUI2Layer</c> when it's 1, up to <c>VertexPaintUI5Layer</c>), and
	/// <c>VertexPaintUIPickColor</c>.
	/// </summary>
	static List<SurfaceAttribute> VertexPaint( List<SurfaceAttribute> attributes, Dictionary<string, IReadOnlyList<SurfaceAttribute>> fields, List<EffectiveField> effective, string type, int line, List<string> problems )
	{
		var at = attributes.FindIndex( a => a.Name == "VertexPaint" );
		if ( at < 0 ) return attributes;
		var field = attributes[at][0];
		var isBool = effective.FirstOrDefault( f => f.Name == field )?.Type == "bool";
		var range = fields.TryGetValue( field, out var declared ) ? declared.FirstOrDefault( a => a.Name == "Range" ) : null;
		var max = isBool ? 1 : range is not null && float.TryParse( range[1], System.Globalization.CultureInfo.InvariantCulture, out var m ) ? (int)m : -1;
		var made = new List<SurfaceAttribute>();
		if ( max < 1 || max > 4 ) problems.Add( $"({line}): error: {type}: [VertexPaint( {field} )] takes a bool, or an int whose [Range( 0, n )] counts up to 4 layers past the first" );
		for ( int n = 1; n <= Math.Min( max, 4 ); n++ ) made.Add( new SurfaceAttribute( "AttributeExpression", [$"VertexPaintUI{n + 1}Layer", $"{field} == {n}"] ) );
		made.Add( new SurfaceAttribute( "Attribute", ["VertexPaintUIPickColor"] ) );
		var result = new List<SurfaceAttribute>( attributes );
		result.RemoveAt( at );
		result.InsertRange( at, made );
		return result;
	}

	/// <summary>Whether a struct's head names <c>ISurface</c>, or an interface the surface contract replaced, among its bases.</summary>
	static bool ConformsToSurface( Match head ) => head.Groups["bases"].Success
		&& head.Groups["bases"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Any( b => b == "ISurface" || RemovedInterfaces.ContainsKey( b ) );

	/// <summary>The surface interfaces this contract replaced, and what a surface writes instead.</summary>
	static readonly Dictionary<string, string> RemovedInterfaces = new( StringComparer.Ordinal )
	{
		["ICombinerSurface"] = "every surface lights through the final combiner",
		["IInterpolatedSurface"] = "name the interpolants with typealias Varyings = X; and read i.Varyings",
		["IInterpolatedCombinerSurface"] = "name the interpolants with typealias Varyings = X; and read i.Varyings",
		["IVertexSurface"] = "declare Displace( VertexSurfaceInput v )",
		["IInterpolatedVertexSurface"] = "declare Vertex( inout WorldVertexInput v, inout Varyings values )",
		["IVertexStageSurface"] = "declare BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )",
		["ILitSurface"] = "declare Light( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample light )",
		["ISunLitSurface"] = "declare SunLight( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample sun )",
		["ICompositeSurface"] = "declare Composite( float4 shaded, SurfaceOutput o, SurfaceInput<Varyings> i )",
		["IShadowSurface"] = "declare ShadowOpacity( SurfaceInput<Varyings> i )",
		["ILayeredSurface"] = "declare ShadeLayers<L : ILayerLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
		["IInterpolatedLayeredSurface"] = "declare ShadeLayers<L : ILayerLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
		["IShadedSurface"] = "declare Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
		["IShadedVertexStageSurface"] = "declare Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
	};

	/// <summary>
	/// Throws, for the module at <paramref name="path"/>, with every problem its declarations have. The engine's own shaders
	/// (<see cref="ShaderFormat.IsEngineShader"/>) may use the engine-internal material vocabulary.
	/// </summary>
	public void Check( string path )
	{
		var problems = Problems.Count != ownProblems.Count && ShaderFormat.IsEngineShader( path ) ? ownProblems : Problems;
		if ( problems.Count == 0 ) return;
		throw new ShaderCompileException( path, string.Join( "\n", problems.Select( p => $"{path}{p}" ) ) );
	}

	/// <summary>The matches of <paramref name="pattern"/> in <see cref="Code"/> that start outside string literals.</summary>
	List<Match> Declared( Regex pattern )
	{
		var declared = new List<Match>();
		foreach ( Match m in pattern.Matches( Code ) )
		{
			if ( Bare[m.Index] != Code[m.Index] ) continue;
			declared.Add( m );
		}

		return declared;
	}

	/// <summary>
	/// What a compile's cache keys add for <paramref name="text"/>: the surface contract level it imports, so a compile is of
	/// the contract the source states.
	/// </summary>
	public static string CacheSalt( string text ) => text is not null && SurfaceImport().Match( text ) is { Success: true } m ? $"|surface{m.Groups["level"].Value}" : "";

	/// <summary><see cref="CacheSalt(string)"/> of a text read already.</summary>
	public static string CacheSalt( ShaderDeclaration declaration ) => declaration.ContractLevel is { } level ? $"|surface{level}" : "";

	[GeneratedRegex( @"\bimport\s+sbox\.surface\.v(?<level>\d+)\s*;" )]
	private static partial Regex SurfaceImport();

	/// <summary>Read <paramref name="text"/>'s declarations.</summary>
	public static ShaderDeclaration Parse( string text ) => new( text );

	/// <summary>
	/// <paramref name="text"/>'s kind (<see cref="Kind"/>) without reading the rest. A VFX <c>.shader</c>'s text is
	/// <see cref="ShaderModuleKind.None"/> until converted (<see cref="ShaderFormat.ModuleText"/>).
	/// </summary>
	public static ShaderModuleKind KindOf( string text ) => Parse( text ).Kind;

	/// <summary>Argument names for a wrapper that forwards a shader entry point's parameters, or null if it cannot forward them.</summary>
	internal static List<string> ParameterNames( string parameters )
	{
		var arguments = new List<string>();
		foreach ( var parameter in parameters.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			// "[in] Type name [: SEMANTIC]": the name is the last word before any semantic
			var declaration = parameter.Split( ':' )[0].Trim();
			var name = Regex.Match( declaration, @"(\w+)\s*$" );
			if ( !name.Success || declaration.Contains( '=' ) ) return null;
			arguments.Add( name.Groups[1].Value );
		}

		return arguments;
	}

	/// <summary><c>"A, B = C"</c> as defines (a name alone is 1).</summary>
	internal static List<(string, string)> Defines( string list )
	{
		var defines = new List<(string, string)>();
		foreach ( var entry in list.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			var parts = entry.Split( '=', 2, StringSplitOptions.TrimEntries );
			defines.Add( (parts[0], parts.Length > 1 ? parts[1] : "1") );
		}

		return defines;
	}

	internal static int LineAt( string text, int index )
	{
		var line = 1;
		for ( int i = 0; i < index && i < text.Length; i++ )
		{
			if ( text[i] == '\n' ) line++;
		}

		return line;
	}

	/// <summary>
	/// <paramref name="text"/> with every <c>//</c> and <c>/* */</c> comment blanked to spaces (newlines kept), as
	/// <c>Code</c>; and the same with string literals' contents blanked too, as <c>Bare</c>. A <c>//</c> in a string isn't a
	/// comment. Positions and lines match the text's; with neither, both are the text itself.
	/// </summary>
	internal static (string Code, string Bare) Masked( string text )
	{
		if ( text.IndexOf( '/' ) < 0 && text.IndexOf( '"' ) < 0 ) return (text, text);
		var chars = text.ToCharArray();
		var strings = new List<int>();
		for ( int i = 0; i < chars.Length; i++ )
		{
			var c = chars[i];
			if ( c == '"' )
			{
				for ( i++; i < chars.Length && chars[i] != '"' && chars[i] != '\n'; i++ )
				{
					strings.Add( i );
					if ( chars[i] == '\\' && i + 1 < chars.Length && chars[i + 1] != '\n' ) strings.Add( ++i );
				}

				continue;
			}

			if ( c != '/' || i + 1 >= chars.Length ) continue;
			if ( chars[i + 1] == '/' )
			{
				for ( ; i < chars.Length && chars[i] != '\n'; i++ )
				{
					if ( chars[i] != '\r' ) chars[i] = ' ';
				}
			}
			else if ( chars[i + 1] == '*' )
			{
				chars[i] = chars[i + 1] = ' ';
				for ( i += 2; i < chars.Length; i++ )
				{
					if ( chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/' )
					{
						chars[i] = chars[i + 1] = ' ';
						i++;
						break;
					}

					if ( chars[i] != '\n' && chars[i] != '\r' ) chars[i] = ' ';
				}
			}
		}

		var code = new string( chars );
		if ( strings.Count == 0 ) return (code, code);
		foreach ( var at in strings )
		{
			if ( chars[at] != '\r' ) chars[at] = ' ';
		}

		return (code, new string( chars ));
	}

	/// <summary>A struct's head, up to its opening brace: its name and the interfaces after its colon.</summary>
	[GeneratedRegex( @"\bstruct\s+(?<name>\w+)\s*(?::\s*(?<bases>[^{]*))?$" )]
	private static partial Regex StructHead();

	[GeneratedRegex( @"^[ \t]*#[ \t]*include[ \t]*[""<](?:[^"">\r\n]*/)?sbox/pass\.slangh[>""]", RegexOptions.Multiline )]
	private static partial Regex PassInclude();

	[GeneratedRegex( @"\[\s*shader\s*\(" )]
	private static partial Regex RawEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""(?<stage>\w+)""\s*\)\s*\][^(]*?\b(?<name>\w+)\s*\(" )]
	private static partial Regex EntryPoint();

	[GeneratedRegex( @"\btypealias\s+Varyings\s*=\s*(?<type>[\w.]+)\s*;" )]
	private static partial Regex VaryingsAlias();

	[GeneratedRegex( @"\btypealias\s+VertexInput\s*=" )]
	private static partial Regex VertexInputAlias();
}
