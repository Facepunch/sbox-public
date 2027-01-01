using System.Text;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>What a module that isn't a surface says it is, by its import (<see cref="PassSyntax"/>).</summary>
public enum PassSyntaxKind
{
	/// <summary><c>import sbox.compute.v1;</c>: compute kernels.</summary>
	Compute,
	/// <summary><c>import sbox.pass.v1;</c>: a graphics pass with its own vertex and pixel entries.</summary>
	Pass,
	/// <summary><c>import sbox.post.v1;</c>: a post-process effect, one struct implementing IPostProcess.</summary>
	Post,
}

/// <summary>
/// The typed syntax of compute, graphics pass and post-process modules (docs/reference/borealis-standalone-modules.md): the module
/// imports its kind, its globals bind by their own names with initializers as defaults and the surface's binding attributes,
/// a graphics pass's features and material values are typed fields, and render state is attributes on the pixel entry. Every
/// name the module declares at the top (its globals, a post struct's fields, its functions, types and constants) compiles
/// behind <see cref="ReservedPrefix"/>, so none meets an engine name, now or later. The compiler lowers it to the pass-module declarations the engine's own modules write (<see cref="Lower"/>), with the
/// author's lines kept where they were, so every reader of a module (<see cref="ShaderFormat.ModuleText"/>) sees one form.
/// The old dialect (<c>#include</c>, <c>Mode</c>, combos, <c>RenderState</c>, <c>&lt; Annotations; &gt;</c>, <c>PROGRAM</c>)
/// is an error in such a module: it stays the engine's own.
/// </summary>
public static partial class PassSyntax
{
	/// <summary>The contract levels of the kinds' imports: <c>import sbox.post.v1;</c> names level 1.</summary>
	public static readonly IReadOnlyList<int> Levels = [1];

	/// <summary>The kind <paramref name="text"/> imports, or null when it imports none (a surface, an engine module).</summary>
	public static PassSyntaxKind? KindOf( string text )
	{
		if ( text is null || !text.Contains( "import", StringComparison.Ordinal ) ) return null;
		var (code, _) = ShaderDeclaration.Masked( text );
		return KindImport().Match( code ) is { Success: true } m ? Kind( m.Groups["kind"].Value ) : null;
	}

	/// <summary>
	/// Whether <paramref name="text"/> is a graphics pass with material values of its own (a global with <c>[Group]</c>,
	/// <c>[Range]</c>, <c>[Color]</c>...), which only a material made with it can set.
	/// </summary>
	public static bool HasMaterialValues( string text )
	{
		if ( KindOf( text ) != PassSyntaxKind.Pass ) return false;
		var (_, bare) = ShaderDeclaration.Masked( text );
		return SurfaceSyntax.Members( text, bare, 0, bare.Length ).Any( m => m.Field is not null && m.Attributes.Any( a => MaterialNames.Contains( a.Name ) ) && !m.Attributes.Any( a => a.Name == "Feature" ) );
	}

	static PassSyntaxKind Kind( string name ) => name switch { "compute" => PassSyntaxKind.Compute, "post" => PassSyntaxKind.Post, _ => PassSyntaxKind.Pass };

	/// <summary>
	/// The prefix of the names a module's own declarations compile under: its globals and features, a post-process struct's
	/// fields, its functions, types and constants (a graphics pass's material values keep their saved names). Values still bind
	/// by the names written (<c>Attribute( "Name" )</c>) and the module's code reads everything by those names, but no engine
	/// name, now or later, can meet one. A module can't use it.
	/// </summary>
	public const string ReservedPrefix = "__sbox_";

	static string Hidden( string name ) => ReservedPrefix + name;

	// A global's attributes: what binds it (the surface's), what makes it a graphics pass's feature or material value
	static readonly string[] BindingNames = ["Engine", "Attribute", "Sampler", "Srgb", "Specialized"];
	static readonly string[] MaterialNames = ["Group", "Subgroup", "Order", "Range", "Color"];
	static readonly string[] FeatureNames = ["Feature", "Group", "Range"];

	// A pixel entry's (or a post struct's) render state and flags; the Slang attributes an entry keeps
	static readonly string[] StateNames = ["Blend", "NoDepthWrite", "DepthWrite", "NoDepthTest", "TwoSided", "DepthBias", "Translucent", "ShaderFlag"];
	static readonly string[] EntryNames = ["shader", "numthreads", "WaveSize"];

	static readonly string[] BlendModes = Enum.GetNames<SurfaceBlend>();

	// What the old dialect wrote, and the typed form of each
	static readonly Dictionary<string, string> OldDeclarations = new( StringComparer.Ordinal )
	{
		["Mode"] = "a module's modes come from its kind and its pixel entry's render state",
		["Feature"] = "declare a feature as a field: [Feature] bool Name; and branch on it with if ( Name )",
		["StaticCombo"] = "declare a feature as a field: [Feature] bool Name; and branch on it with if ( Name )",
		["DynamicCombo"] = "branch on a value the draw sets: a uniform branch costs less than a combo",
		["DynamicComboFromFeature"] = "declare a feature as a field: [Feature] bool Name;",
		["SpecializationCombo"] = "use [Specialized] on a global",
		["ComboRule"] = "features are fields: a rule is code that reads them",
		["StaticComboRule"] = "features are fields: a rule is code that reads them",
		["DynamicComboRule"] = "features are fields: a rule is code that reads them",
		["FeatureRule"] = "features are fields: a rule is code that reads them",
		["RenderState"] = "put [Blend( BlendMode.X )], [NoDepthWrite], [DepthWrite], [NoDepthTest], [TwoSided] or [DepthBias( constant, slope )] on the pixel entry",
		["BoolAttribute"] = "put [ShaderFlag( \"Name\" )] on the pixel entry",
		["IntAttribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["FloatAttribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["Float2Attribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["Float3Attribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["Float4Attribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["StringAttribute"] = "a shader's own attributes are flags: put [ShaderFlag( \"Name\" )] on the pixel entry",
		["CreateInputTexture2D"] = "a pass's textures are the draw's: Texture2D Name; or [Attribute( \"Name\" )] Texture2D X; a material's are a surface's fields",
		["CreateInputTextureCube"] = "a pass's textures are the draw's: TextureCube Name; or [Attribute( \"Name\" )] TextureCube X; a material's are a surface's fields",
		["ExpandPrimitives"] = "expanding primitives is engine-internal",
		["GpuDrivenVariant"] = "the engine makes every author's GPU-driven form itself",
	};

	/// <summary>
	/// The pass-module text <paramref name="text"/> stands for: a generated head (the pass-module declarations, the kind's
	/// header, the features as combos, the mesh or UI types where the module names them), then the module's own lines in
	/// place (<c>#line 1</c>) with its import blanked and its typed declarations written as annotated ones, then a generated
	/// tail (the pixel entry's render state; a post module's stages round its struct). Throws
	/// <see cref="ShaderCompileException"/> naming each problem by line: the old dialect, an unknown or misplaced attribute, a
	/// default that isn't a constant.
	/// </summary>
	public static string Lower( string path, string text )
	{
		var (code, bare) = ShaderDeclaration.Masked( text );
		var problems = new List<string>();
		void Problem( int index, string message ) => problems.Add( $"({ShaderDeclaration.LineAt( text, index )}): error: {message}" );

		var imports = KindImport().Matches( code );
		if ( imports.Count == 0 ) return text;
		var kind = Kind( imports[0].Groups["kind"].Value );
		var kindName = kind switch { PassSyntaxKind.Compute => "compute module", PassSyntaxKind.Post => "post-process module", _ => "graphics pass" };
		if ( imports.Count > 1 ) Problem( imports[1].Index, "a module imports one of sbox.compute.v1, sbox.pass.v1 and sbox.post.v1" );
		var level = int.Parse( imports[0].Groups["level"].Value, System.Globalization.CultureInfo.InvariantCulture );
		if ( !Levels.Contains( level ) ) Problem( imports[0].Index, $"sbox.{imports[0].Groups["kind"].Value}.v{level}: this engine's levels are {string.Join( ", ", Levels.Select( l => $"v{l}" ) )}" );

		var members = SurfaceSyntax.Members( text, bare, 0, bare.Length );
		var lists = new List<(int Open, int Close)>();
		void Lists( IEnumerable<WrittenMember> of )
		{
			foreach ( var m in of ) lists.AddRange( m.Lists.Select( l => (l.Open, l.Close) ) );
		}

		Lists( members );
		bool InList( int index ) => lists.Exists( l => index > l.Open && index < l.Close );

		OldDialect( code, bare, kindName, InList, Problem );
		foreach ( Match r in ReservedName().Matches( bare ) ) Problem( r.Index, $"{r.Value}: names starting with {ReservedPrefix} are the compiler's" );

		var edits = new List<(int Start, int End, string Text)>();
		void Blank( int start, int end ) => edits.Add( (start, end, Blanked( text, start, end )) );
		void Replace( int start, int end, string with ) => edits.Add( (start, end, with + Newlines( text, start, end )) );

		var vocabulary = new SurfaceVocabulary( text, "module", [], [], problems );
		var features = new StringBuilder();
		var renames = new Dictionary<string, string>( StringComparer.Ordinal );
		var states = new List<string>();
		var extensions = new Dictionary<string, StringBuilder>( StringComparer.Ordinal );
		var entries = new List<(string Stage, string Name, int Index)>();
		var postStructs = new List<(string Name, int Index, bool Shades)>();
		// The module's own names at the top, each compiled under the reserved prefix (Own); other structs' bodies and their
		// members' names, which a rename leaves alone; the post struct's body
		var scopes = new List<(int Open, int Close, HashSet<string> Names)>();
		var postBody = (Open: -1, Close: -1);
		var opaque = true;

		foreach ( var m in members )
		{
			var declaration = bare[m.Start..m.End];
			if ( !m.HasBody )
			{
				if ( KindImport().IsMatch( code[m.Start..m.End] ) )
				{
					Blank( m.Start, m.End );
					continue;
				}

				if ( m.Field is { } field && !Regex.IsMatch( declaration, @"^\s*(?:groupshared|static|const|extern)\b" ) )
				{
					Global( m, field.Type, field.Name );
				}
				else
				{
					Unknown( m.Attributes, "a declaration", [] );
					if ( DeclaredName( m ) is { } declared ) Own( declared );
				}

				continue;
			}

			var open = bare.IndexOf( '{', m.Start );
			var head = open < 0 || open >= m.End ? declaration : bare[m.Start..open];
			if ( StructHead().Match( head ) is { Success: true } s )
			{
				var name = s.Groups["name"].Value;
				var bases = s.Groups["bases"].Success ? s.Groups["bases"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) : [];
				Own( name );
				if ( kind == PassSyntaxKind.Post && bases.Contains( "IPostProcess" ) )
				{
					PostStruct( m, name, open );
				}
				else
				{
					Unknown( m.Attributes, $"struct {name}", [] );
					var names = SurfaceSyntax.Members( text, bare, open + 1, m.End - 1 ).Select( b => b.Field?.Name ?? b.Method ).Where( n => n is not null ).ToHashSet( StringComparer.Ordinal );
					scopes.Add( (open, m.End - 1, names) );
				}

				continue;
			}

			if ( ExtensionHead().Match( head ) is { Success: true } e && kind == PassSyntaxKind.Pass && e.Groups["name"].Value is "VertexInput" or "PixelInput" )
			{
				Unknown( m.Attributes, $"extension {e.Groups["name"].Value}", [] );
				var fields = extensions.TryGetValue( e.Groups["name"].Value, out var b ) ? b : extensions[e.Groups["name"].Value] = new StringBuilder();
				fields.Append( "#line " ).Append( ShaderDeclaration.LineAt( text, open + 1 ) ).Append( '\n' ).Append( text[(open + 1)..(m.End - 1)].TrimEnd() ).Append( '\n' );
				foreach ( var l in m.Lists ) Blank( l.Open, l.Close + 1 );
				Blank( m.Start, m.End );
				continue;
			}

			if ( m.Method is { } method && m.Attributes.FirstOrDefault( a => a.Name == "shader" ) is { } shader )
			{
				Entry( m, method, SurfaceSyntax.String( shader[0] ) ?? "" );
				continue;
			}

			// Any other function or declaration keeps Slang's attributes; ours here are misplaced
			if ( (m.Method ?? (NamedType().Match( head ) is { Success: true } t ? t.Groups["name"].Value : null)) is { } named ) Own( named );
			foreach ( var a in m.Attributes )
			{
				if ( Misplaced( a, m.Method ?? "this declaration" ) ) continue;
				if ( StateNames.Contains( a.Name ) ) Problem( a.Index, $"{m.Method ?? "this declaration"}: [{a.Name}] goes on the pixel entry ([shader( \"pixel\" )] MainPs){(kind == PassSyntaxKind.Post ? " or, in a post-process module, the struct implementing IPostProcess" : "")}" );
				else if ( BindingNames.Contains( a.Name ) || MaterialNames.Contains( a.Name ) || a.Name == "Feature" ) Problem( a.Index, $"{m.Method ?? "this declaration"}: [{a.Name}] goes on a global" );
				else if ( a.Name is "Surface" or "PostProcess" or "Material" ) Problem( a.Index, $"{m.Method ?? "this declaration"}: [{a.Name}] isn't an attribute of a {kindName}" );
			}
		}

		// What the kind needs: its entries, or its struct
		switch ( kind )
		{
			case PassSyntaxKind.Compute when !entries.Exists( e => e.Stage == "compute" ):
				Problem( imports[0].Index, "a compute module has a [shader( \"compute\" )] MainCs" );
				break;
			case PassSyntaxKind.Pass when !entries.Exists( e => e.Stage == "pixel" ):
				Problem( imports[0].Index, "a graphics pass has a [shader( \"pixel\" )] MainPs" );
				break;
			case PassSyntaxKind.Post when postStructs.Count == 0:
				Problem( imports[0].Index, "a post-process module has one struct implementing IPostProcess: public struct Name : IPostProcess { public float4 Shade( PostInput i ) { ... } }" );
				break;
			case PassSyntaxKind.Post when postStructs.Count > 1:
				Problem( postStructs[1].Index, $"Expected one struct implementing IPostProcess in this module; this one declares {postStructs.Count}: {string.Join( ", ", postStructs.Select( p => p.Name ) )}" );
				break;
		}

		foreach ( var post in postStructs.Where( p => !p.Shades ) ) Problem( post.Index, $"{post.Name}: an IPostProcess has float4 Shade( PostInput i )" );

		// The mesh types (VertexInput, PixelInput, the engine's vertex processing) or the UI ones, where the module names them
		var mesh = kind == PassSyntaxKind.Pass && MeshName().IsMatch( bare );
		var ui = kind == PassSyntaxKind.Pass && UiName().IsMatch( bare );
		if ( mesh && ui ) Problem( UiName().Match( bare ).Index, "a graphics pass draws meshes (VertexInput, PixelInput) or UI (UiInput), not both" );
		if ( kind == PassSyntaxKind.Pass && !ui && !entries.Exists( e => e.Stage == "vertex" ) ) Problem( imports[0].Index, "a graphics pass has a [shader( \"vertex\" )] MainVs, unless its pixel entry takes UiInput" );

		// The module's globals compile under names no engine global has: a material value's is the saved one (g_fl, g_v, g_b
		// or g_n and its own), as a surface field's is, any other's its own behind the reserved prefix. A use is renamed where
		// the module reads it (and as this.Name in the post struct), not where another struct's member of that name is meant.
		foreach ( var (from, to) in renames )
		{
			foreach ( Match r in Regex.Matches( bare, $@"(?<![\w.]|::)(?<this>\bthis\s*\.\s*)?{Regex.Escape( from )}\b" ) )
			{
				if ( r.Groups["this"].Success && (r.Index <= postBody.Open || r.Index >= postBody.Close) ) continue;
				if ( edits.Exists( e => r.Index >= e.Start && r.Index < e.End ) ) continue;
				if ( scopes.Exists( s => r.Index > s.Open && r.Index < s.Close && s.Names.Contains( from ) ) ) continue;
				edits.Add( (r.Index, r.Index + r.Length, to) );
			}
		}

		if ( problems.Count > 0 ) throw new ShaderCompileException( path, string.Join( "\n", problems.Distinct().Select( p => $"{path}{p}" ) ) );

		// The head: what the module is, its features, the kind's declarations
		var preamble = new StringBuilder();
		preamble.Append( "#include \"sbox/pass.slangh\"\n" );
		switch ( kind )
		{
			case PassSyntaxKind.Compute:
				preamble.Append( "Mode( Default );\n" );
				break;
			case PassSyntaxKind.Post:
				preamble.Append( "Mode( Default );\nMode( Forward );\n" );
				break;
			default:
				if ( !mesh ) preamble.Append( "Mode( Default );\n" );
				preamble.Append( "Mode( Forward );\n" );
				if ( mesh && opaque ) preamble.Append( "Mode( Depth );\n" );
				break;
		}

		preamble.Append( features );
		preamble.Append( "#include \"" ).Append( ImportHeader( $"sbox.{imports[0].Groups["kind"].Value}.v{level}" ) ).Append( "\"\n" );
		if ( mesh )
		{
			preamble.Append( "#include \"sbox/shared.slangh\"\n" );
			preamble.Append( "struct VertexInput\n{\n#include \"sbox/common_vertex_input.slangh\"\n" ).Append( extensions.GetValueOrDefault( "VertexInput" ) ).Append( "};\n" );
			preamble.Append( "struct PixelInput\n{\n#include \"sbox/common_pixel_input.slangh\"\n" ).Append( extensions.GetValueOrDefault( "PixelInput" ) ).Append( "};\n" );
			preamble.Append( "#include \"sbox/vertex.slangh\"\n#include \"sbox/pixel.slangh\"\n" );
		}

		if ( ui )
		{
			preamble.Append( "#include \"sbox/ui/features.slangh\"\n#include \"sbox/ui/common.slangh\"\n#include \"sbox/ui/vertex.slangh\"\n#include \"sbox/ui/pixel.slangh\"\n" );
			preamble.Append( "typedef PS_INPUT UiInput;\n" );
		}

		preamble.Append( "#line 1\n" );

		// The module, its lines kept
		var body = new StringBuilder( text.Length + 256 );
		var at = 0;
		foreach ( var (start, end, with) in edits.OrderBy( e => e.Start ).ThenBy( e => e.End ) )
		{
			if ( start < at ) continue;
			body.Append( text, at, start - at ).Append( with );
			at = end;
		}

		body.Append( text, at, text.Length - at );

		// The tail: the pixel stage's render state, a post module's stages
		var tail = new StringBuilder( "\n" );
		foreach ( var state in states ) tail.Append( state ).Append( '\n' );
		if ( kind == PassSyntaxKind.Post && postStructs.Count == 1 ) tail.Append( PostStages( renames.GetValueOrDefault( postStructs[0].Name, postStructs[0].Name ) ) );

		return preamble.ToString() + body + tail;

		// What a declaration without a body names (a static const, a groupshared array, a typedef), or null
		string DeclaredName( WrittenMember m ) => m.HasBody ? null : Declared().Match( bare[m.Start..m.End] ) is { Success: true } d ? d.Groups["name"].Value : null;

		// A name the module declares at the top: its own, compiled behind the reserved prefix so the engine's never meet it
		void Own( string name )
		{
			if ( !renames.ContainsKey( name ) ) renames[name] = Hidden( name );
		}

		// A global: a feature, a material value or a value the engine or the draw binds
		void Global( WrittenMember m, string type, string name )
		{
			var written = m.Attributes.ToList();
			foreach ( var l in m.Lists ) Blank( l.Open, l.Close + 1 );
			if ( written.Exists( a => a.Name == "Feature" ) )
			{
				if ( kind != PassSyntaxKind.Pass )
				{
					Problem( written.First( a => a.Name == "Feature" ).Index, $"{name}: [Feature] is a graphics pass's (import sbox.pass.v1): a {kindName} has no material" );
					return;
				}

				Unknown( written, name, FeatureNames );
				Feature( m, type, name, written );
				return;
			}

			if ( written.Exists( a => MaterialNames.Contains( a.Name ) ) )
			{
				if ( kind != PassSyntaxKind.Pass )
				{
					var a = written.First( a => MaterialNames.Contains( a.Name ) );
					Problem( a.Index, $"{name}: [{a.Name}] makes a material value, which a {kindName} doesn't have: its values are the draw's, by name" );
					return;
				}

				Unknown( written, name, [.. MaterialNames] );
				Material( m, type, name, written );
				return;
			}

			Bound( m, type, name, written, m.Start, m.End );
		}

		// A value the engine or the draw binds: by its own name unless an attribute names another
		void Bound( WrittenMember m, string type, string name, List<WrittenAttribute> written, int start, int end )
		{
			foreach ( var a in written.Where( a => !BindingNames.Contains( a.Name ) ) )
			{
				if ( Misplaced( a, name ) ) continue;

				if ( StateNames.Contains( a.Name ) )
				{
					Problem( a.Index, $"{name}: [{a.Name}] goes on the pixel entry ([shader( \"pixel\" )] MainPs){(kind == PassSyntaxKind.Post ? " or, in a post-process module, the struct implementing IPostProcess" : "")}" );
					continue;
				}

				if ( kind == PassSyntaxKind.Post && (a.Name == "Feature" || MaterialNames.Contains( a.Name )) )
				{
					Problem( a.Index, $"{name}: [{a.Name}] makes a {(a.Name == "Feature" ? "feature" : "material value")}, which a {kindName} doesn't have: its values are the draw's, by name" );
					continue;
				}

				var suggestion = SurfaceSyntax.Suggest( a.Name, [.. BindingNames, .. kind == PassSyntaxKind.Pass ? MaterialNames.Append( "Feature" ) : []] );
				Problem( a.Index, $"{name}: [{a.Name}] isn't an attribute of a {kindName}'s global{(suggestion is null ? "" : $": did you mean [{suggestion}]?")}" );
			}

			var annotations = vocabulary.Annotations( name, written.Where( a => BindingNames.Contains( a.Name ) ), type, m.Initializer );
			if ( annotations is null ) return;
			if ( !written.Exists( a => a.Name is "Engine" or "Attribute" or "Sampler" ) ) annotations = $"Attribute( \"{name}\" ); " + annotations;
			renames[name] = Hidden( name );
			Replace( start, end, $"{type} {Hidden( name )} < {annotations}>;" );
		}

		// A feature: a static combo of the material's, read as a constant
		void Feature( WrittenMember m, string type, string name, List<WrittenAttribute> written )
		{
			var index = written.First( a => a.Name == "Feature" ).Index;
			if ( type is not ("bool" or "int") )
			{
				Problem( index, $"{name}: a [Feature] is a bool or an int, not {type}" );
				return;
			}

			if ( m.Initializer is not null ) Problem( m.Initializer.Index, $"{name}: a feature starts off; the material turns it on, so it has no initializer" );
			var (min, max) = (0, 1);
			if ( written.FirstOrDefault( a => a.Name == "Range" ) is { } range )
			{
				if ( type != "int" || SurfaceSyntax.Number( range[0] ) is not { } lo || SurfaceSyntax.Number( range[1] ) is not { } hi || lo != MathF.Floor( lo ) || hi != MathF.Floor( hi ) || lo > hi )
				{
					Problem( range.Index, $"{name}: an int [Feature]'s [Range( min, max )] takes two whole numbers" );
					return;
				}

				(min, max) = ((int)lo, (int)hi);
			}

			var upper = SurfaceVocabulary.UpperSnake( name );
			var group = written.FirstOrDefault( a => a.Name == "Group" ) is { } g ? SurfaceSyntax.String( g[0] ) : null;
			features.Append( $"Feature( F_{upper}, {min}..{max}{(group is null ? "" : $", \"{group}\"")} );\nStaticCombo( S_{upper}, F_{upper}, Sys( ALL ) );\n" );
			renames[name] = Hidden( name );
			Replace( m.Start, m.End, type == "bool" ? $"static const bool {Hidden( name )} = ( S_{upper} != 0 );" : $"static const int {Hidden( name )} = S_{upper};" );
		}

		// A material value: shown in the material editor, saved under the surface's name for it
		void Material( WrittenMember m, string type, string name, List<WrittenAttribute> written )
		{
			if ( SurfaceSyntax.Shape( type ) is not { } shape )
			{
				Problem( written[0].Index, $"{name}: a material value is a float, floatN, int or bool, not {type}" );
				return;
			}

			var group = written.FirstOrDefault( a => a.Name == "Group" );
			if ( group is null )
			{
				Problem( written[0].Index, $"{name}: [{written[0].Name}] is a material value's, which has a [Group( \"Name\" )]" );
				return;
			}

			var annotations = new StringBuilder();
			if ( written.Exists( a => a.Name == "Color" ) ) annotations.Append( "UiType( Color ); " );
			var defaults = m.Initializer is null ? new float[shape.Components] : SurfaceSyntax.Constant( m.Initializer.Text, type );
			if ( defaults is null )
			{
				Problem( m.Initializer.Index, SurfaceVocabulary.NotConstant( name, type, m.Initializer.Text ) );
				return;
			}

			annotations.Append( defaults.Length == 1 ? "Default( " : $"Default{defaults.Length}( " ).AppendJoin( ", ", defaults.Select( SurfaceSyntax.Format ) ).Append( " ); " );
			if ( written.FirstOrDefault( a => a.Name == "Range" ) is { } range )
			{
				if ( SurfaceSyntax.Number( range[0] ) is not { } min || SurfaceSyntax.Number( range[1] ) is not { } max )
				{
					Problem( range.Index, $"{name}: [Range( min, max )] takes two numbers" );
					return;
				}

				annotations.Append( shape.Components == 1 ? "Range( " : $"Range{shape.Components}( " )
					.AppendJoin( ", ", Enumerable.Repeat( min, shape.Components ).Concat( Enumerable.Repeat( max, shape.Components ) ).Select( SurfaceSyntax.Format ) ).Append( " ); " );
			}

			string Text( WrittenAttribute a ) => a is null ? null : SurfaceSyntax.String( a[0] );
			float? Order( WrittenAttribute a, int index ) => a is null ? null : SurfaceSyntax.Number( a[index] );
			var subgroup = written.FirstOrDefault( a => a.Name == "Subgroup" );
			var groupText = new StringBuilder( Text( group ) ?? "" );
			if ( Order( group, 1 ) is { } groupOrder ) groupText.Append( ',' ).Append( SurfaceSyntax.Format( groupOrder ) );
			if ( Text( subgroup ) is { } sub )
			{
				groupText.Append( '/' ).Append( sub );
				if ( Order( subgroup, 1 ) is { } subOrder ) groupText.Append( ',' ).Append( SurfaceSyntax.Format( subOrder ) );
			}

			if ( Order( written.FirstOrDefault( a => a.Name == "Order" ), 0 ) is { } item ) groupText.Append( '/' ).Append( SurfaceSyntax.Format( item ) );
			annotations.Append( "UiGroup( \"" ).Append( groupText ).Append( "\" ); " );

			var saved = (shape.Scalar, shape.Components) switch { ("float", 1 ) => "g_fl", ("float", _ ) => "g_v", ("bool", _ ) => "g_b", _ => "g_n" } + name;
			renames[name] = saved;
			Replace( m.Start, m.End, $"{type} {saved} < {annotations}>;" );
		}

		// An entry: its stage's name, its render state, the Slang attributes kept
		void Entry( WrittenMember m, string method, string stage )
		{
			var index = m.Attributes.First( a => a.Name == "shader" ).Index;
			entries.Add( (stage, method, index) );
			var expected = (kind, stage) switch
			{
				(PassSyntaxKind.Post, _ ) => null,
				(PassSyntaxKind.Compute, "compute" ) => "MainCs",
				(PassSyntaxKind.Pass, "vertex" ) => "MainVs",
				(PassSyntaxKind.Pass, "pixel" ) => "MainPs",
				_ => "",
			};

			if ( expected is null ) Problem( index, $"{method}: a post-process module's stages are the engine's; its struct implementing IPostProcess has Shade( PostInput i )" );
			else if ( expected.Length == 0 ) Problem( index, $"{method}: a {kindName} has no {stage} stage" );
			else if ( method != expected ) Problem( index, $"{method}: a {kindName}'s {stage} entry is {expected}" );

			var pixel = kind == PassSyntaxKind.Pass && stage == "pixel";
			foreach ( var list in m.Lists )
			{
				var kept = new List<string>();
				foreach ( var a in list.Attributes )
				{
					if ( EntryNames.Contains( a.Name ) ) kept.Add( a.Arguments.Count == 0 ? a.Name : $"{a.Name}( {string.Join( ", ", a.Arguments )} )" );
					else if ( (pixel && StateNames.Contains( a.Name )) || Misplaced( a, method ) ) continue;
					else if ( StateNames.Contains( a.Name ) ) Problem( a.Index, $"{method}: [{a.Name}] goes on the pixel entry ([shader( \"pixel\" )] MainPs){(kind == PassSyntaxKind.Post ? " or, in a post-process module, the struct implementing IPostProcess" : "")}" );
					else Unknown( [a], method, [.. StateNames, .. EntryNames] );
				}

				Replace( list.Open, list.Close + 1, kept.Count == 0 ? "" : $"[{string.Join( ", ", kept )}]" );
			}

			if ( pixel ) States( m.Attributes.Where( a => StateNames.Contains( a.Name ) ), method );
		}

		// The struct a post-process module draws: its fields the draw's values (globals bound by their names), its own attributes the render state
		void PostStruct( WrittenMember m, string name, int open )
		{
			var close = m.End - 1;
			var body = SurfaceSyntax.Members( text, bare, open + 1, close );
			Lists( body );
			if ( postBody.Open < 0 ) postBody = (open, close);
			scopes.Add( (open, close, body.Where( b => b.Field is null ).Select( b => b.Method ?? DeclaredName( b ) ).Where( n => n is not null ).ToHashSet( StringComparer.Ordinal )) );
			postStructs.Add( (name, m.Start, body.Exists( b => b.Method == "Shade" )) );
			foreach ( var a in m.Attributes.Where( a => !StateNames.Contains( a.Name ) ) ) Unknown( [a], name, StateNames );
			foreach ( var l in m.Lists ) Blank( l.Open, l.Close + 1 );
			States( m.Attributes.Where( a => StateNames.Contains( a.Name ) ), name );

			var globals = new StringBuilder();
			foreach ( var f in body )
			{
				if ( f.HasBody || f.Field is not { } field || Regex.IsMatch( bare[f.Start..f.End], @"^\s*(?:static|const)\b" ) ) continue;
				foreach ( var l in f.Lists ) Blank( l.Open, l.Close + 1 );
				var before = edits.Count;
				Bound( f, field.Type, field.Name, [.. f.Attributes], f.Start, f.End );
				if ( edits.Count == before ) continue;

				// The field is blanked where it was, and declared as a global after the struct, on its closing line
				var declared = edits[^1];
				edits[^1] = (declared.Start, declared.End, Blanked( text, declared.Start, declared.End ));
				globals.Append( ' ' ).Append( declared.Text.TrimEnd( '\r', '\n' ) );
			}

			if ( globals.Length > 0 ) edits.Add( (m.End, m.End, ";" + globals) );
		}

		// Render state and attributes, from a pixel entry's or a post struct's attributes
		void States( IEnumerable<WrittenAttribute> written, string where )
		{
			foreach ( var a in written )
			{
				switch ( a.Name )
				{
					case "Blend":
						var mode = SurfaceSyntax.Member( a[0], "BlendMode" );
						if ( mode is null || !BlendModes.Contains( mode ) )
						{
							var suggestion = SurfaceSyntax.Suggest( mode ?? a[0] ?? "", BlendModes );
							Problem( a.Index, $"{where}: [Blend] takes BlendMode.{string.Join( ", BlendMode.", BlendModes )}, not {mode ?? a[0] ?? "nothing"}{(suggestion is null ? "" : $": did you mean BlendMode.{suggestion}?")}" );
							break;
						}

						opaque &= mode == "Opaque";
						states.AddRange( Blend( Enum.Parse<SurfaceBlend>( mode ) ) );
						break;
					case "NoDepthWrite":
						opaque = false;
						states.Add( "RenderState( DepthWriteEnable, false );" );
						break;
					case "DepthWrite":
						states.Add( "RenderState( DepthWriteEnable, true );" );
						break;
					case "NoDepthTest":
						opaque = false;
						states.Add( "RenderState( DepthEnable, false );" );
						break;
					case "TwoSided":
						states.Add( "RenderState( CullMode, NONE );" );
						break;
					case "DepthBias":
						if ( SurfaceSyntax.Number( a[0] ) is not { } constant || SurfaceSyntax.Number( a[1] ) is not { } slope )
						{
							Problem( a.Index, $"{where}: [DepthBias( constant, slope )] takes two numbers" );
							break;
						}

						states.Add( $"RenderState( DepthBias, {SurfaceSyntax.Format( constant )} );" );
						states.Add( $"RenderState( SlopeScaleDepthBias, {SurfaceSyntax.Format( slope )} );" );
						break;
					case "Translucent":
						opaque = false;
						states.Add( "BoolAttribute( translucent, true );" );
						break;
					case "ShaderFlag":
						if ( a.Arguments.Count != 1 || SurfaceSyntax.String( a[0] ) is not { } attribute || !Regex.IsMatch( attribute, @"^[A-Za-z_]\w*$" ) )
						{
							Problem( a.Index, $"{where}: [ShaderFlag( \"Name\" )] takes the name of a flag the shader sets" );
							break;
						}

						states.Add( $"BoolAttribute( {attribute}, true );" );
						break;
				}
			}
		}

		// Attributes outside a place's vocabulary
		void Unknown( IEnumerable<WrittenAttribute> written, string where, string[] names )
		{
			foreach ( var a in written )
			{
				if ( names.Contains( a.Name ) || Misplaced( a, where ) ) continue;
				var suggestion = SurfaceSyntax.Suggest( a.Name, names );
				Problem( a.Index, $"{where}: [{a.Name}] isn't an attribute {(names.Length == 0 ? "it takes" : $"it takes ({string.Join( ", ", names )})")}{(suggestion is null ? "" : $": did you mean [{suggestion}]?")}" );
			}
		}

		// [Attribute] and [ShaderFlag] where they don't go, and the old [DrawAttribute]: an error saying where each goes
		bool Misplaced( WrittenAttribute a, string where )
		{
			var bound = kind == PassSyntaxKind.Post ? "a global or a field of the struct implementing IPostProcess" : "a global";
			var flagged = kind switch { PassSyntaxKind.Post => "the struct implementing IPostProcess", PassSyntaxKind.Pass => "the pixel entry ([shader( \"pixel\" )] MainPs)", _ => null };
			var flag = flagged is null ? $"a {kindName} has no flags" : $"a flag the shader sets is [ShaderFlag( \"Name\" )] on {flagged}";
			switch ( a.Name )
			{
				case "DrawAttribute":
					Problem( a.Index, $"{where}: [DrawAttribute] is [Attribute( \"Name\" )]: it goes on {bound}, binding it to the attribute Name" );
					return true;
				case "Attribute":
					Problem( a.Index, $"{where}: [Attribute( \"Name\" )] binds {bound} to the attribute Name, so it goes on one; {flag}" );
					return true;
				case "ShaderFlag":
					Problem( a.Index, $"{where}: [ShaderFlag( \"Name\" )] {(flagged is null ? $"isn't a {kindName}'s: {flag}" : $"goes on {flagged}")}" );
					return true;
				default:
					return false;
			}
		}
	}

	/// <summary>The render states of a blend mode, as a surface's are.</summary>
	static IEnumerable<string> Blend( SurfaceBlend blend )
	{
		if ( blend == SurfaceBlend.Opaque )
		{
			yield return "RenderState( BlendEnable, false );";
			yield break;
		}

		var (source, destination) = blend switch
		{
			SurfaceBlend.Alpha => ("SRC_ALPHA", "INV_SRC_ALPHA"),
			SurfaceBlend.Premultiplied => ("ONE", "INV_SRC_ALPHA"),
			SurfaceBlend.Additive => ("SRC_ALPHA", "ONE"),
			SurfaceBlend.Multiply => ("ZERO", "SRC_COLOR"),
			SurfaceBlend.Mod2x => ("DEST_COLOR", "SRC_COLOR"),
			_ => ("DEST_COLOR", "ONE"),
		};

		yield return "RenderState( BlendEnable, true );";
		yield return $"RenderState( SrcBlend, {source} );";
		yield return $"RenderState( DstBlend, {destination} );";
	}

	/// <summary>A post-process module's stages: the engine's fullscreen vertex stage and a pixel entry calling the struct's Shade.</summary>
	static string PostStages( string name ) => $$"""
		struct PostVertexInput
		{
			float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
			float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
		};

		struct PostVaryings
		{
			float2 vTexCoord : TEXCOORD0;
			float4 vPosition : SV_Position;
		};

		[shader( "vertex" )] PostVaryings MainVs( PostVertexInput i )
		{
			PostVaryings o;
			o.vPosition = float4( i.vPositionOs.xy, 0.0f, 1.0f );
			o.vTexCoord = i.vTexCoord;
			return o;
		}

		[shader( "pixel" )] float4 MainPs( PostVaryings v ) : SV_Target0
		{
			PostInput i;
			i.Position = v.vPosition;
			i.Uv = v.vTexCoord;
			{{name}} effect = {};
			return effect.Shade( i );
		}

		""";

	/// <summary>The old dialect in a typed module, each use a problem with the typed form.</summary>
	static void OldDialect( string code, string bare, string kindName, Func<int, bool> inList, Action<int, string> problem )
	{
		foreach ( Match m in Directive().Matches( code ) )
		{
			var word = m.Groups["word"].Value;
			var instead = word switch
			{
				"include" => "the kind's declarations come with its import",
				"define" => "write a static const, or a function",
				"if" or "ifdef" or "ifndef" or "elif" or "else" or "endif" => "branch on a [Feature] field (if ( Name )) or a value the draw sets",
				_ => "a typed module has no preprocessor",
			};

			problem( m.Index, $"#{word} is the old dialect, which a {kindName} doesn't use: {instead}" );
		}

		foreach ( Match m in OldDeclaration().Matches( bare ) )
		{
			if ( inList( m.Index ) ) continue;
			var name = m.Groups["name"].Value;
			problem( m.Index, $"{name}( ... ) is the old dialect, which a {kindName} doesn't use: {OldDeclarations[name]}" );
		}

		foreach ( Match m in Annotation().Matches( bare ) )
		{
			var instead = m.Groups["name"].Value == "Semantic" ? "a vertex input needs only its semantic (: POSITION)" : "write [Attribute( \"Name\" )], [Engine( EngineResource.X )], [Sampler( ... )] or [Srgb] before the declaration, its default as its initializer";
			problem( m.Index, $"< {m.Groups["name"].Value}( ... ); > is the old dialect's annotation, which a {kindName} doesn't use: {instead}" );
		}

		foreach ( Match m in ProgramName().Matches( bare ) )
		{
			problem( m.Index, $"{m.Value} is the old dialect, which a {kindName} doesn't use: each stage is its entry, and code only one stage calls is that stage's" );
		}
	}

	/// <summary>Spaces for <c>[start, end)</c> of <paramref name="text"/>, its line breaks kept.</summary>
	static string Blanked( string text, int start, int end )
	{
		var chars = new char[end - start];
		for ( int i = start; i < end; i++ ) chars[i - start] = text[i] is '\n' or '\r' ? text[i] : ' ';
		return new string( chars );
	}

	/// <summary>The line breaks in <c>[start, end)</c>, so a rewrite spanning lines keeps the lines after it where they were.</summary>
	static string Newlines( string text, int start, int end )
	{
		var count = 0;
		for ( int i = start; i < end; i++ ) if ( text[i] == '\n' ) count++;
		return count == 0 ? "" : new string( '\n', count );
	}

	[GeneratedRegex( @"^[ \t]*import[ \t]+sbox\.(?<kind>compute|pass|post)\.v(?<level>\d+)[ \t]*;", RegexOptions.Multiline )]
	private static partial Regex KindImport();

	[GeneratedRegex( @"^[ \t]*#[ \t]*(?<word>\w+)", RegexOptions.Multiline )]
	private static partial Regex Directive();

	[GeneratedRegex( @"(?<![\w.])(?<name>Mode|Feature|StaticCombo|DynamicCombo|DynamicComboFromFeature|SpecializationCombo|ComboRule|StaticComboRule|DynamicComboRule|FeatureRule|RenderState|BoolAttribute|IntAttribute|FloatAttribute|Float2Attribute|Float3Attribute|Float4Attribute|StringAttribute|CreateInputTexture2D|CreateInputTextureCube|ExpandPrimitives|GpuDrivenVariant)\s*\(" )]
	private static partial Regex OldDeclaration();

	[GeneratedRegex( @"<\s*(?<name>[A-Za-z_]\w*)\s*\((?:[^<>{};()]|\([^<>{};()]*\))*\)\s*;(?:\s*[A-Za-z_]\w*\s*\((?:[^<>{};()]|\([^<>{};()]*\))*\)\s*;)*\s*>" )]
	private static partial Regex Annotation();

	[GeneratedRegex( @"(?<![\w.])(?:PROGRAM|VFX_PROGRAM_\w+)\b" )]
	private static partial Regex ProgramName();

	[GeneratedRegex( @"\bstruct\s+(?<name>\w+)\s*(?::\s*(?<bases>[^{]*))?$" )]
	private static partial Regex StructHead();

	[GeneratedRegex( @"^\s*extension\s+(?<name>\w+)\s*$" )]
	private static partial Regex ExtensionHead();

	[GeneratedRegex( @"(?<![\w.])(?:VertexInput|PixelInput|ProcessVertex|FinalizeVertex)\b" )]
	private static partial Regex MeshName();

	[GeneratedRegex( @"(?<![\w.])UiInput\b" )]
	private static partial Regex UiName();

	[GeneratedRegex( @"(?<!\w)__sbox_\w*" )]
	private static partial Regex ReservedName();

	// A declaration without a body that names something: a static const, a groupshared array, a typedef or typealias
	[GeneratedRegex( @"^\s*(?:typealias\s+(?<name>[A-Za-z_]\w*)\s*=.*|typedef\s+.*?(?<name>[A-Za-z_]\w*)\s*|(?:(?:static|const|groupshared|extern|uniform|inline|public|internal|private)\s+)*[A-Za-z_][\w:.]*(?:\s*<[^>;{}]*>)?\s+(?<name>[A-Za-z_]\w*)\s*(?:\[[^\]]*\]\s*)*(?::\s*\w+\s*)?(?:=[^;]*)?)\s*;?\s*$", RegexOptions.Singleline )]
	private static partial Regex Declared();

	// A type or namespace with a body that isn't a struct
	[GeneratedRegex( @"\b(?:enum|interface|namespace)\s+(?<name>[A-Za-z_]\w*)" )]
	private static partial Regex NamedType();
}
