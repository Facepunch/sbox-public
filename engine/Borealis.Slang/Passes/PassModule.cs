using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// A pass module: a fullscreen, UI, tools or compute shader on the raw tier, with no surface or <c>[Material]</c> record. Its entry
/// points are <c>MainVs</c> and <c>MainPs</c>, or <c>MainCs</c>; it keeps the declarations of the <c>.shader</c> it was
/// converted from (<c>DynamicCombo</c>, <c>StaticCombo</c>, <c>Feature</c>, <c>RenderState</c>), which
/// <c>sbox/pass.slangh</c> compiles to nothing and the compiler reads here. Each combo is a define: a module compiles
/// once per stage and combo values, as vfx compiles each combo. See docs/reference/borealis-slang-materials.md.
/// </summary>
public sealed partial class PassModule
{
	/// <summary>The module's file.</summary>
	public string Path { get; }

	/// <summary>Its text.</summary>
	public string Text { get; }

	internal SlangOutput Archive { get; set; }
	internal string PackageIdentity { get; set; }

	readonly System.Collections.Concurrent.ConcurrentDictionary<StageKind, string> stageTexts = new();

	/// <summary>
	/// Its text as a stage's compile reads it: the other stages' entry functions blanked (<see cref="EntryStages"/>), so a
	/// module writes its entry points side by side and the combos declared inside one are that stage's.
	/// </summary>
	public string StageText( StageKind stage ) => stageTexts.GetOrAdd( stage, s => EntryStages.For( Text, s, Include, Path ) );

	/// <summary>Its text for the stage <c>PROGRAM</c> names in these values (<see cref="ProgramValues(StageKind)"/>); as written without one.</summary>
	string StageText( IReadOnlyDictionary<string, int> all ) => all.TryGetValue( "PROGRAM", out var program )
		? StageText( program switch { 1 => StageKind.Vertex, 6 => StageKind.Compute, 9 => StageKind.Task, 10 => StageKind.Mesh, _ => StageKind.Pixel } )
		: Text;

	ShaderDeclaration declaration;

	/// <summary>
	/// A surface's material layout, reflected, that its generated material inputs were made from
	/// (<see cref="SurfaceDeclarations"/>); null for any other module, or a surface with inputs of its own.
	/// </summary>
	internal MaterialLayout SurfaceLayout { get; private init; }

	/// <summary>What its text declares (<see cref="ShaderDeclaration"/>), read once.</summary>
	public ShaderDeclaration Declaration => declaration ??= ShaderDeclaration.Parse( Text );

	/// <summary>Its features (<c>Feature( F_X, 0..1 )</c>), which static combos can follow.</summary>
	public IReadOnlyList<PassCombo> Features { get; private set; }

	readonly Dictionary<StageKind, IReadOnlyList<PassCombo>> combos = new();
	readonly Dictionary<StageKind, List<(string Kind, string[] Arguments)>> rules = new();
	readonly Dictionary<StageKind, List<(string Kind, string[] Arguments)>> staticRules = new();
	readonly HashSet<StageKind> stages = new();
	readonly HashSet<StageKind> gpuDriven = new();
	readonly Dictionary<StageKind, string> gpuDrivenConditions = new();

	/// <summary>
	/// The define a stage's GPU-driven form compiles with (<c>GpuDrivenVariant( condition )</c>): a dynamic combo of the stage,
	/// 0..1, which only the GPU-driven variant sets, and which the stage's rules allow only where the condition holds.
	/// Engine-internal: only the engine's own modules (<see cref="ShaderFormat.IsEngineShader"/>) name it or the directive;
	/// every other module's form is generated (<see cref="GeneratesGpuDriven"/>).
	/// </summary>
	public const string GpuDrivenCombo = "BOREALIS_GPU_DRIVEN";

	/// <summary>
	/// Whether its GPU-driven form is generated from its own vertex and pixel stages (<see cref="EmbeddedGpuDriven"/>), where
	/// it doesn't compile its draws staying CPU-driven: every module but the engine's own that has a form, made from a
	/// package's embedded source (<see cref="PassConverter.FromEmbedded"/>) or written by an author.
	/// </summary>
	public bool GeneratesGpuDriven { get; }

	/// <summary>
	/// Its modes as it declares them (<c>Mode( Depth, S_MODE_DEPTH );</c>), name and arguments, in order; empty for a module
	/// converted from a <c>.shader</c>, whose <c>.shader_c</c> names them. A module that declares its modes is standalone: it
	/// describes its shader, and Borealis.Vulkan reads no <c>.shader_c</c> for it.
	/// </summary>
	public IReadOnlyList<(string Name, string[] Arguments)> Modes { get; }

	/// <summary>Whether it describes its own shader (<see cref="Modes"/>).</summary>
	public bool Standalone => Modes.Count > 0;

	/// <summary>
	/// Whether this module includes the engine's standard mesh vertex and pixel headers (<c>common/vertex.hlsl</c> +
	/// <c>common/pixel.hlsl</c> or <c>sbox/vertex.slangh</c> + <c>sbox/pixel.slangh</c>), so the standard surface can stand
	/// in for it while it compiles.
	/// </summary>
	public bool UsesStandardSurface { get; }

	/// <summary>Whether the stage has a GPU-driven form: an engine module's <c>GpuDrivenVariant( condition )</c>, or a generated one (<see cref="GeneratesGpuDriven"/>).</summary>
	public bool HasGpuDriven( StageKind stage ) => gpuDriven.Contains( stage );

	/// <summary>Whether the stage's GPU-driven condition holds for these combo values (false without a GPU-driven form).</summary>
	public bool GpuDrivenAllows( StageKind stage, IReadOnlyDictionary<string, int> values ) =>
		gpuDrivenConditions.TryGetValue( stage, out var condition ) && PassPreprocessor.Evaluate( condition, values ) is { } v && v != "0";

	readonly IReadOnlyList<string> searchPaths;

	PassModule( string path, string text, IReadOnlyList<string> searchPaths, bool generateGpuDriven = false )
	{
		Path = path;
		Text = text;
		GeneratesGpuDriven = EmbeddedGpuDriven.Generates( text );
		// The legacy include set last (LegacyShaders): what vfx-flavoured text names, as the MATERIAL_INPUTS block's features
		this.searchPaths = LegacyShaders.With( searchPaths ?? [] );

		// Each stage's lines, its includes' with them: what declares its combos, features and entry point
		var missing = false;
		var hasStandardVertex = false;
		var hasStandardPixel = false;
		PassPreprocessor.Includer include = ( from, name ) =>
		{
			var normalized = name.Replace( '\\', '/' );
			if ( normalized.Equals( "common/vertex.hlsl", StringComparison.OrdinalIgnoreCase ) || normalized.Equals( "sbox/vertex.slangh", StringComparison.OrdinalIgnoreCase ) ) hasStandardVertex = true;
			if ( normalized.Equals( "common/pixel.hlsl", StringComparison.OrdinalIgnoreCase ) || normalized.Equals( "sbox/pixel.slangh", StringComparison.OrdinalIgnoreCase ) ) hasStandardPixel = true;
			var found = Include( from, name );
			missing |= found is null;
			return found;
		};

		var lines = new Dictionary<StageKind, List<string>>();
		foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute, StageKind.Task, StageKind.Mesh } ) lines[stage] = PassPreprocessor.ActiveLines( path, StageText( stage ), ProgramValues( stage ), include );
		UsesStandardSurface = hasStandardVertex && hasStandardPixel;

		var features = new List<PassCombo>();
		foreach ( var line in lines.Values.SelectMany( l => l ) )
		{
			var m = FeatureLine().Match( line );
			if ( !m.Success || features.Exists( f => f.Name == m.Groups["name"].Value ) ) continue;
			var (min, max) = Range( m.Groups["range"].Value );
			features.Add( new PassCombo( m.Groups["name"].Value, min, max, true, null ) );
		}

		Features = features;

		var modes = new List<(string, string[])>();
		foreach ( Match m in ModeLine().Matches( text ) ) modes.Add( (m.Groups["name"].Value, m.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries )) );
		Modes = modes;

		foreach ( var (stage, active) in lines )
		{
			var found = new List<PassCombo>();
			var stageRules = new List<(string, string[])>();
			var stageStaticRules = new List<(string, string[])>();
			foreach ( var line in active )
			{
				if ( RuleLine().Match( line ) is { Success: true } rule )
				{
					(rule.Groups["static"].Success ? stageStaticRules : stageRules).Add( (rule.Groups["kind"].Value, rule.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries )) );
					continue;
				}

				// An entry point marked [shader], or one an include defines (UI shaders' MainVs comes from sbox/ui/vertex.slangh)
				// A GPU-driven form: its define is a combo of the stage, allowed only where the condition holds
				if ( GpuDrivenLine().Match( line ) is { Success: true } variant )
				{
					if ( gpuDriven.Add( stage ) )
					{
						gpuDrivenConditions[stage] = variant.Groups["condition"].Value.Trim();
						found.Add( new PassCombo( GpuDrivenCombo, 0, 1, false, null ) );
						stageRules.Add( ("Requires1", [GpuDrivenCombo, variant.Groups["condition"].Value.Trim()]) );
					}

					continue;
				}

				var comment = line.IndexOf( "//", StringComparison.Ordinal );
				var code = comment >= 0 ? line[..comment] : line;
				if ( EntryLine( stage ).IsMatch( code ) || EntryDefinition( stage ).IsMatch( code ) ) stages.Add( stage );
				var m = ComboLine().Match( line );
				if ( !m.Success ) continue;

				var name = m.Groups["name"].Value;
				if ( found.Exists( c => c.Name == name ) ) continue;
				var range = m.Groups["range"].Value.Trim();
				var feature = m.Groups["feature"].Success ? m.Groups["feature"].Value : range.StartsWith( "F_", StringComparison.Ordinal ) ? range : null;
				int min, max;
				if ( range.StartsWith( "F_", StringComparison.Ordinal ) )
				{
					var f = features.Find( x => x.Name == feature );
					(min, max) = f is null ? (0, 1) : (f.Min, f.Max);
				}
				else
				{
					(min, max) = Range( range );
				}

				found.Add( new PassCombo( name, min, max, m.Groups["kind"].Value == "Static", feature ) );
			}

			// An entry only some combos have (depth_only's pixel stage, for alpha test and fading alone): looked for with every
			// combo at its last value too, since every one at its first leaves it out
			if ( !stages.Contains( stage ) && found.Count > 0 )
			{
				var last = ProgramValues( stage );
				foreach ( var combo in found ) last[combo.Name] = combo.Max;
				if ( HasEntry( stage, PassPreprocessor.ActiveLines( path, StageText( stage ), last, include ) ) ) stages.Add( stage );
			}

			// Has checks individual variants for stages that appear only between the combo extremes.

			combos[stage] = found;
			rules[stage] = stageRules;
			staticRules[stage] = stageStaticRules;
		}

		// An author's module gets the form a package's embedded source does: its vertex and pixel stages as written, wrapped
		if ( generateGpuDriven && !GeneratesGpuDriven && GeneratedGpuDrivenRefusal() is null )
		{
			GeneratesGpuDriven = true;
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
			{
				gpuDriven.Add( stage );
				gpuDrivenConditions[stage] = "1";
				combos[stage] = [.. combos[stage], new PassCombo( GpuDrivenCombo, 0, 1, false, null )];
				rules[stage].Add( ("Requires1", [GpuDrivenCombo, "1"]) );
			}
		}

		// Use the archive's declarations for private headers omitted from the player's install.
		if ( missing && SlangOutput.Of( Path )?.DeclarationsOf( Text ) is { } declarations ) ReadDeclarations( declarations );
	}

	/// <summary>
	/// What it declares, includes and all: its features, each stage's combos, rules and GPU-driven condition, its stages and
	/// binding names. The offline compile keeps it (<see cref="SlangOutput"/>) for an install without the private headers.
	/// </summary>
	internal byte[] Declarations()
	{
		using var stream = new MemoryStream();
		using ( var w = new BinaryWriter( stream ) )
		{
			void Combos( IReadOnlyList<PassCombo> list )
			{
				w.Write( list.Count );
				foreach ( var c in list )
				{
					w.Write( c.Name );
					w.Write( c.Min );
					w.Write( c.Max );
					w.Write( c.Static );
					w.Write( c.Feature ?? "" );
				}
			}

			void Rules( List<(string Kind, string[] Arguments)> list )
			{
				w.Write( list.Count );
				foreach ( var (kind, arguments) in list )
				{
					w.Write( kind );
					w.Write( arguments.Length );
					foreach ( var argument in arguments ) w.Write( argument );
				}
			}

			Combos( Features );
			w.Write( combos.Count );
			foreach ( var (stage, list) in combos )
			{
				w.Write( (int)stage );
				Combos( list );
				Rules( rules.TryGetValue( stage, out var r ) ? r : [] );
				Rules( staticRules.TryGetValue( stage, out var s ) ? s : [] );
				w.Write( Has( stage ) );
				w.Write( gpuDrivenConditions.TryGetValue( stage, out var condition ) ? condition : "" );
			}

			var names = BindingNames().Order( StringComparer.Ordinal ).ToList();
			w.Write( names.Count );
			foreach ( var name in names ) w.Write( name );
		}

		return stream.ToArray();
	}

	/// <summary>The stages an offline compile's record of its module (<see cref="Declarations"/>) says it has.</summary>
	internal static IReadOnlyCollection<StageKind> DeclaredStages( byte[] declarations )
	{
		var module = new PassModule( "declarations", "", [] );
		module.ReadDeclarations( declarations );
		return module.stages;
	}

	internal void ReadDeclarations( byte[] bytes )
	{
		using var r = new BinaryReader( new MemoryStream( bytes, writable: false ) );
		List<PassCombo> Combos()
		{
			var list = new List<PassCombo>();
			for ( int i = r.ReadInt32(); i > 0; i-- )
			{
				var (name, min, max, isStatic, feature) = (r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadBoolean(), r.ReadString());
				list.Add( new PassCombo( name, min, max, isStatic, feature.Length > 0 ? feature : null ) );
			}

			return list;
		}

		List<(string, string[])> Rules()
		{
			var list = new List<(string, string[])>();
			for ( int i = r.ReadInt32(); i > 0; i-- )
			{
				var kind = r.ReadString();
				var arguments = new string[r.ReadInt32()];
				for ( int a = 0; a < arguments.Length; a++ ) arguments[a] = r.ReadString();
				list.Add( (kind, arguments) );
			}

			return list;
		}

		Features = Combos();
		combos.Clear();
		rules.Clear();
		staticRules.Clear();
		stages.Clear();
		gpuDriven.Clear();
		gpuDrivenConditions.Clear();
		for ( int i = r.ReadInt32(); i > 0; i-- )
		{
			var stage = (StageKind)r.ReadInt32();
			combos[stage] = Combos();
			rules[stage] = Rules();
			staticRules[stage] = Rules();
			if ( r.ReadBoolean() ) stages.Add( stage );
			var condition = r.ReadString();
			if ( condition.Length == 0 ) continue;
			gpuDriven.Add( stage );
			gpuDrivenConditions[stage] = condition;
		}

		var names = new HashSet<string>( StringComparer.Ordinal );
		for ( int i = r.ReadInt32(); i > 0; i-- ) names.Add( r.ReadString() );
		bindingNames = names;
	}

	// Reconstruct material declarations from shipped reflection. Never run Slang to reflect a cooked surface.
	internal static PassModule FromArchive( string path, string text, IReadOnlyList<string> folders, MaterialLayout layout, bool pass = false )
	{
		var paths = SlangCompiler.WithPackage( folders, SlangCompiler.PackageFolders( path ) );
		if ( layout is not null && ShaderDeclaration.Parse( text ).HasMaterial && !SurfaceDeclarations.HasOwnBlock( path, text ) )
		{
			var includes = LegacyShaders.With( paths );
			var block = SurfaceDeclarations.Generate( layout, System.IO.Path.GetFileNameWithoutExtension( path ),
				name => SurfaceDeclarations.ReadInclude( name, includes ) );
			text += "\n#if " + SurfaceDeclarations.BlockDefine + "\n" + block + "#endif\n";
		}
		return new PassModule( path, text, paths, generateGpuDriven: pass && !PassConverter.IsFromEmbedded( text ) ) { SurfaceLayout = layout };
	}

	/// <summary>Read the module at <paramref name="path"/>, finding its includes beside it and in <paramref name="searchPaths"/>.</summary>
	public static PassModule Read( string path, IReadOnlyList<string> searchPaths = null ) => FromText( System.IO.Path.GetFullPath( path ), File.ReadAllText( path ), searchPaths );

	/// <summary>
	/// Read a module from text, reported as <paramref name="path"/>. A VFX shader's text is the standalone module it converts
	/// to (<see cref="ShaderFormat.ModuleText"/>: a <see cref="ShaderCompileException"/> with the reason for one it doesn't).
	/// A surface's text gets its generated material inputs (<see cref="SurfaceDeclarations"/>) as its <c>MATERIAL_INPUTS</c> block.
	/// </summary>
	public static PassModule FromText( string path, string text, IReadOnlyList<string> searchPaths = null )
	{
		// Whether a draw is GPU-driven is the engine's business: only its own modules declare a GPU-driven form, and every
		// other module (an author's, or one made from a package's embedded source) gets one generated
		var author = !ShaderFormat.IsEngineShader( path ) && !PassConverter.IsFromEmbedded( text );
		if ( author ) RefuseEngineInternal( path, text );
		text = ShaderFormat.ModuleText( path, text );
		// A module written out of a compiled file finds its package's other files as the package's content root found them
		if ( SlangCompiler.PackageFolders( path ) is { Count: > 0 } package ) searchPaths = SlangCompiler.WithPackage( searchPaths ?? [], package );
		var appended = SurfaceDeclarations.Append( path, text, searchPaths, out var layout );
		var module = new PassModule( path, appended, searchPaths, generateGpuDriven: author ) { SurfaceLayout = layout };
		if ( author ) module.RefuseEngineInternalIncludes();
		return module;
	}

	/// <summary>
	/// Throws <see cref="ShaderCompileException"/> when an author's text (comments aside) names <see cref="GpuDrivenCombo"/> or
	/// <c>GpuDrivenVariant</c>: the engine makes every author's GPU-driven form itself (<see cref="GeneratesGpuDriven"/>).
	/// </summary>
	internal static void RefuseEngineInternal( string path, string text )
	{
		if ( text is null || (!text.Contains( GpuDrivenCombo, StringComparison.Ordinal ) && !text.Contains( "GpuDrivenVariant", StringComparison.Ordinal )) ) return;
		var code = Comment().Replace( text, m => new string( '\n', m.Value.Count( c => c == '\n' ) ) );
		if ( EngineInternalName().Match( code ) is not { Success: true } name ) return;
		var line = code.AsSpan( 0, name.Index ).Count( '\n' ) + 1;
		throw new ShaderCompileException( path, $"line {line}: {name.Value} is engine-internal. The engine draws everything GPU-driven where it can, making a shader's " +
			"GPU-driven form from its own vertex and pixel stages, and draws CPU-driven where it can't: write each stage once, with no " +
			$"{GpuDrivenCombo} branch or GpuDrivenVariant line." );
	}

	/// <summary><see cref="RefuseEngineInternal"/> for every file it can include that isn't the engine's.</summary>
	void RefuseEngineInternalIncludes()
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void Scan( string from, string text )
		{
			foreach ( var name in PassPreprocessor.IncludeNames( text ) )
			{
				if ( Include( from, name ) is not { } include || ShaderFormat.IsEngineShader( include.Path ) || !seen.Add( include.Path ) ) continue;
				RefuseEngineInternal( include.Path, include.Text );
				Scan( include.Path, include.Text );
			}
		}

		Scan( Path, Text );
	}

	[GeneratedRegex( @"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline )]
	private static partial Regex Comment();

	[GeneratedRegex( @"\b(?:BOREALIS_GPU_DRIVEN|GpuDrivenVariant)\b" )]
	private static partial Regex EngineInternalName();

	/// <summary>
	/// Why an author's module gets no generated GPU-driven form (<see cref="GeneratesGpuDriven"/>), or null when it does: as for
	/// a package's embedded source (<see cref="EmbeddedGpuDriven.Refuse"/>), a mesh material's vertex and pixel stages, no
	/// compute, task or mesh stage, a <c>MainVs</c> of its own taking no system value but <c>SV_VertexID</c> and
	/// <c>SV_InstanceID</c>; and no expanded primitives or <c>[Material]</c> record, which the generated form doesn't read.
	/// </summary>
	string GeneratedGpuDrivenRefusal()
	{
		if ( ShaderDeclaration.KindOf( Text ) != ShaderModuleKind.Pass ) return "it isn't a pass module";
		if ( Declaration.HasMaterial ) return "it has a [Material] record";
		foreach ( var other in new[] { StageKind.Compute, StageKind.Task, StageKind.Mesh } )
		{
			if ( Has( other ) ) return $"it has a {other} stage";
		}

		if ( !Has( StageKind.Vertex ) || !Has( StageKind.Pixel ) ) return "it has no vertex and pixel stages";
		if ( StageText( StageKind.Vertex ).Split( '\n' ).Any( l => ExpansionLine().IsMatch( l ) ) ) return "its vertex stage expands primitives";
		return EmbeddedGpuDriven.Refuse( new Dictionary<string, string> { ["VFX_PROGRAM_VS"] = StageText( StageKind.Vertex ), ["VFX_PROGRAM_PS"] = StageText( StageKind.Pixel ) } );
	}

	IReadOnlyCollection<string> bindingNames;

	/// <summary>
	/// The names its globals can be bound by: every identifier and <c>Attribute( "Name" )</c> in its text and every file it
	/// includes (whatever the combos), so each variable, buffer, attribute, sampler state, source and combo. More than a
	/// variant binds, never less. A <c>.shader_c</c>'s variables say these for a compiled shader; for one only a module
	/// describes, these are what code that sets values by token (<c>StringToken.Literal</c>) is matched against.
	/// </summary>
	public IReadOnlyCollection<string> BindingNames()
	{
		if ( bindingNames is { } known ) return known;

		var found = new HashSet<string>( StringComparer.Ordinal );
		var bySpan = found.GetAlternateLookup<ReadOnlySpan<char>>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void Scan( string from, string text )
		{
			foreach ( Match m in AttributeName().Matches( text ) ) found.Add( m.Groups["name"].Value );
			// Every identifier of the module and its includes, most of them many times: a string only for each new one
			foreach ( var m in Identifier().EnumerateMatches( text ) ) bySpan.Add( text.AsSpan( m.Index, m.Length ) );
			// Every include the preprocessor can follow, read as it reads them, whatever the combos
			foreach ( var name in PassPreprocessor.IncludeNames( text ) )
			{
				if ( Include( from, name ) is { } include && seen.Add( include.Path ) ) Scan( include.Path, include.Text );
			}
		}

		Scan( Path, Text );
		scannedIncludes = seen;
		foreach ( var list in combos.Values ) found.UnionWith( list.Select( c => c.Name ) );
		found.UnionWith( Features.Select( f => f.Name ) );
		return bindingNames = found;
	}

	[GeneratedRegex( @"\bAttribute\(\s*""(?<name>[^""]+)""" )]
	private static partial Regex AttributeName();

	[GeneratedRegex( @"\b[A-Za-z_]\w+" )]
	private static partial Regex Identifier();

	HashSet<string> scannedIncludes;

	/// <summary>The includes <see cref="BindingNames"/> read, by path; null before it has (or when the offline compile's record says them).</summary>
	internal IReadOnlyCollection<string> ScannedIncludes => scannedIncludes;

	static readonly Dictionary<string, (DateTime Time, long Length, string Text)> includes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>An include's path and text, from the including file's folder or the search paths; null when there's none.</summary>
	(string Path, string Text)? Include( string from, string name )
	{
		name = IncludeName( name );
		var here = System.IO.Path.GetDirectoryName( from );

		// Found within the last check interval and no source written since (Recheck): its text as read then, without looking
		// at the disk again
		if ( resolved.TryGetValue( (here, name), out var hit ) && Environment.TickCount64 - hit.At < IncludeCheckMs && hit.Rechecks == System.Threading.Volatile.Read( ref rechecks ) )
		{
			lock ( includes )
			{
				if ( includes.TryGetValue( hit.Full, out var cached ) ) return (hit.Full, cached.Text);
			}
		}

		var found = FindInclude( here, name );
		if ( found is { } f ) resolved[(here, name)] = (f.Path, Environment.TickCount64, System.Threading.Volatile.Read( ref rechecks ));
		return found;
	}

	readonly System.Collections.Concurrent.ConcurrentDictionary<(string Here, string Name), (string Full, long At, int Rechecks)> resolved = new();

	/// <summary>An include's name as it's looked for: forward slashes, and a replaced header's replacement.</summary>
	static string IncludeName( string name )
	{
		name = name.Replace( '\\', '/' );
		return SlangHeaders.Replaced.TryGetValue( name, out var ours ) ? ours : name;
	}

	/// <summary>
	/// Resolve all reachable includes across combo branches using the current search order.
	/// </summary>
	internal List<(string Path, string Text)> IncludesNow()
	{
		var found = new List<(string Path, string Text)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void Scan( string from, string text )
		{
			foreach ( var name in PassPreprocessor.IncludeNames( text ) )
			{
				if ( FindInclude( System.IO.Path.GetDirectoryName( from ), IncludeName( name ) ) is not { } include || !seen.Add( include.Path ) ) continue;
				found.Add( include );
				Scan( include.Path, include.Text );
			}
		}

		Scan( Path, Text );
		return found;
	}

	(string Path, string Text)? FindInclude( string here, string name )
	{
		var folders = new List<string>();
		if ( here is { Length: > 0 } ) folders.Add( here );
		folders.AddRange( searchPaths );
		foreach ( var folder in folders )
		{
			var path = System.IO.Path.GetFullPath( System.IO.Path.Combine( folder, name ) );
			// A legacy include from the set native embeds, never the folder
			if ( LegacyShaders.IsEmbedded( path ) )
			{
				if ( LegacyShaders.EmbeddedText( path ) is { } embedded ) return (path, embedded);
				continue;
			}

			if ( PathCase.Existing( path ) is not { } full ) continue;

			var info = new FileInfo( full );
			lock ( includes )
			{
				// Its time and length, as PassCache.FileHash looks: an edit within the file system's clock tick keeps the time
				if ( !includes.TryGetValue( full, out var known ) || known.Time != info.LastWriteTimeUtc || known.Length != info.Length )
					includes[full] = known = (info.LastWriteTimeUtc, info.Length, File.ReadAllText( full ));
				return (full, known.Text);
			}
		}

		return null;
	}

	/// <summary>
	/// Reuse preprocessed lines for this combination while the module and its includes are current.
	/// </summary>
	List<string> Lines( Dictionary<string, int> all )
	{
		var made = Preprocess( all );
		readingIncludes?.AddRange( made.Includes );
		return made.Lines;
	}

	/// <summary>
	/// How long a module trusts what it preprocessed before checking the includes it read again (each check reads every
	/// include's time): edits show within this long. For tests that edit an include and ask again at once.
	/// </summary>
	internal static long IncludeCheckMs { get; set; } = 1000;

	/// <summary>
	/// Cache the entry point, render states and expansion alongside the lines for this combination.
	/// </summary>
	Preprocessed Preprocess( Dictionary<string, int> all ) => Preprocess( all, KeyOf( all ) );

	/// <summary>
	/// Cache the ordinally sorted name=value key shared with <see cref="DerivedCacheFolder"/>.
	/// The stored copy must be independent of the caller's mutable dictionary.
	/// </summary>
	internal string KeyOf( Dictionary<string, int> values )
	{
		var probe = new ValuesKey( values );
		if ( keys.TryGetValue( probe, out var known ) ) return known;
		var copy = new Dictionary<string, int>( values, StringComparer.Ordinal );
		return keys.GetOrAdd( new ValuesKey( copy ), string.Join( ';', copy.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) ) );
	}

	readonly System.Collections.Concurrent.ConcurrentDictionary<ValuesKey, string> keys = new();

	/// <summary>A set of values compared by what it holds, names ordinal: the same names with the same values are equal.</summary>
	readonly struct ValuesKey( Dictionary<string, int> values ) : IEquatable<ValuesKey>
	{
		readonly Dictionary<string, int> values = values;
		readonly int hash = Hash( values );

		static int Hash( Dictionary<string, int> values )
		{
			// Order-free: the same entries added in any order hash the same
			var hash = values.Count;
			foreach ( var (name, value) in values ) hash += HashCode.Combine( StringComparer.Ordinal.GetHashCode( name ), value );
			return hash;
		}

		public bool Equals( ValuesKey other )
		{
			if ( hash != other.hash || values.Count != other.values.Count ) return false;
			// Looked up in the one compared by ordinal (the kept copy), so names differing in case aren't the same
			var (these, those) = Ordinal( other.values ) ? (values, other.values) : (other.values, values);
			if ( !Ordinal( those ) ) return false;
			foreach ( var (name, value) in these )
			{
				if ( !those.TryGetValue( name, out var v ) || v != value ) return false;
			}

			return true;
		}

		static bool Ordinal( Dictionary<string, int> d ) => ReferenceEquals( d.Comparer, StringComparer.Ordinal ) || ReferenceEquals( d.Comparer, EqualityComparer<string>.Default );

		public override bool Equals( object obj ) => obj is ValuesKey other && Equals( other );

		public override int GetHashCode() => hash;
	}

	/// <summary>
	/// <see cref="ProgramValues(StageKind)"/> with <paramref name="values"/> over them, in this thread's scratch dictionary: for reads that
	/// look them up and keep nothing of them (<see cref="KeyOf"/> copies what it keeps).
	/// </summary>
	static Dictionary<string, int> ScratchValues( StageKind stage, IReadOnlyDictionary<string, int> values, HashSet<string> only = null )
	{
		var all = scratchValues ??= new Dictionary<string, int>( StringComparer.Ordinal );
		all.Clear();
		ProgramValues( stage, all );
		foreach ( var (name, value) in values )
		{
			if ( only is null || only.Contains( name ) ) all[name] = value;
		}
		return all;
	}

	[ThreadStatic]
	static Dictionary<string, int> scratchValues;

	static int rechecks;

	/// <summary>
	/// A shader source was written (<see cref="SlangCompiler.SourceChanged"/>): what was preprocessed before isn't trusted
	/// without a look, and is preprocessed again (an include it didn't find may be there now).
	/// </summary>
	internal static void Recheck() => System.Threading.Interlocked.Increment( ref rechecks );

	/// <summary>
	/// Whether an entry's includes are as they were, looked at again at most every <see cref="IncludeCheckMs"/>; never one
	/// preprocessed before the last <see cref="Recheck"/>.
	/// </summary>
	static bool Current( Preprocessed known )
	{
		if ( known.Rechecks != System.Threading.Volatile.Read( ref rechecks ) ) return false;
		var now = Environment.TickCount64;
		if ( now - System.Threading.Volatile.Read( ref known.CheckedAt ) < IncludeCheckMs ) return true;
		if ( !known.Includes.TrueForAll( i => PassCache.FileHash( i.Path ) == i.Hash ) ) return false;
		System.Threading.Volatile.Write( ref known.CheckedAt, now );
		return true;
	}

	/// <summary>Lines the last preprocessing of each program (<c>PROGRAM</c>'s value) made: the next one's starting size.</summary>
	readonly int[] lineCounts = new int[11];

	/// <summary>Modules preprocessed for some values, by any module: for tests that check a read was kept.</summary>
	internal static int Preprocesses;

	Preprocessed Preprocess( Dictionary<string, int> all, string key )
	{
		if ( TryGetPreprocessed( key, out var known ) ) return known;

		System.Threading.Interlocked.Increment( ref Preprocesses );
		var read = new List<(string Path, string Hash)>();
		List<string> made;
		using ( SlangCompiler.Zone( CompilePhase.Preprocess ) )
		{
			var program = all.TryGetValue( "PROGRAM", out var p ) && (uint)p < (uint)lineCounts.Length ? p : 0;
			made = PassPreprocessor.ActiveLines( Path, StageText( all ), all, ( from, name ) =>
			{
				var found = Include( from, name );
				if ( found is { } f ) read.Add( (f.Path, PassCache.FileHash( f.Path )) );
				return found;
			}, lineCounts[program] + 64 );
			lineCounts[program] = made.Count;
		}

		return CachePreprocessed( key, new Preprocessed( made, read ) );
	}

	/// <summary>
	/// Something read from the lines for these values (a stage's entry, the render states, the expansion): from this run's
	/// preprocessing, else from <see cref="DerivedCacheFolder"/>'s copy while the includes it read are unchanged, else
	/// preprocessed and kept in both.
	/// </summary>
	T Derived<T>( Dictionary<string, int> all, string what, Func<List<string>, T> reading, Func<T, string> encode, Func<string, T> decode )
	{
		var key = KeyOf( all );
		if ( TryGetPreprocessed( key, out var known ) )
		{
			// Preprocessed this run for another read: this one is kept too
			var read = known.Read( what, reading );
			if ( KeptRead( key, what ) is null ) KeepRead( key, what, encode( read ), known.Includes );
			return read;
		}

		if ( KeptRead( key, what ) is { } text ) return decode( text );

		var made = Preprocess( all, key );
		var value = made.Read( what, reading );
		KeepRead( key, what, encode( value ), made.Includes );
		return value;
	}

	/// <summary>A module's lines for some values, the includes they read, and what's been read from them.</summary>
	sealed class Preprocessed( List<string> lines, List<(string Path, string Hash)> includes )
	{
		public List<string> Lines { get; } = lines;
		public List<(string Path, string Hash)> Includes { get; } = includes;
		public long CheckedAt = Environment.TickCount64;
		public readonly int Rechecks = System.Threading.Volatile.Read( ref rechecks );

		readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> read = new( StringComparer.Ordinal );

		/// <summary>Something read from the lines (a stage's entry, the render states), read once.</summary>
		public T Read<T>( string what, Func<List<string>, T> reading ) => (T)read.GetOrAdd( what, _ => reading( Lines ) );
	}

	// Keep only recent preprocessed line buffers so enumerating many combinations cannot retain gigabytes of expanded
	// source text; the small derived results (entry presence, render states, expansion) remain cached in derived entries.
	const int MaxCachedPreprocesses = 64;
	readonly object linesGate = new();
	readonly Dictionary<string, LinkedListNode<(string Key, Preprocessed Entry)>> lines = new( StringComparer.Ordinal );
	readonly LinkedList<(string Key, Preprocessed Entry)> linesOrder = new();

	bool TryGetPreprocessed( string key, out Preprocessed entry )
	{
		LinkedListNode<(string Key, Preprocessed Entry)> node;
		Preprocessed candidate;
		lock ( linesGate )
		{
			if ( !lines.TryGetValue( key, out node ) )
			{
				entry = null;
				return false;
			}

			candidate = node.Value.Entry;
		}

		if ( Current( candidate ) )
		{
			lock ( linesGate )
			{
				if ( lines.TryGetValue( key, out var current ) && ReferenceEquals( current, node ) && ReferenceEquals( current.Value.Entry, candidate ) )
				{
					linesOrder.Remove( current );
					linesOrder.AddFirst( current );
				}
			}

			entry = candidate;
			return true;
		}

		lock ( linesGate )
		{
			if ( lines.TryGetValue( key, out var current ) && ReferenceEquals( current, node ) && ReferenceEquals( current.Value.Entry, candidate ) )
			{
				linesOrder.Remove( current );
				lines.Remove( key );
			}
		}

		entry = null;
		return false;
	}

	Preprocessed CachePreprocessed( string key, Preprocessed entry )
	{
		lock ( linesGate )
		{
			if ( lines.TryGetValue( key, out var existing ) )
			{
				existing.Value = (key, entry);
				linesOrder.Remove( existing );
				linesOrder.AddFirst( existing );
			}
			else
			{
				lines[key] = linesOrder.AddFirst( (key, entry) );
				while ( lines.Count > MaxCachedPreprocesses )
				{
					var oldest = linesOrder.Last;
					linesOrder.RemoveLast();
					lines.Remove( oldest.Value.Key );
				}
			}
		}

		return entry;
	}

	/// <summary>
	/// Whether it can have an entry point for the stage (<c>MainVs</c>, <c>MainPs</c>, <c>MainCs</c>, <c>MainTs</c>,
	/// <c>MainMs</c>) for some combo values: found with every combo at its first value or every one at its last, declared by
	/// its offline compile, or named by a definition in its text or any file it can include, whatever the combos (one under
	/// <c>#if ( A &amp;&amp; !B )</c>, absent with every combo at either end, found as it loads without going through the
	/// combinations). Which values have it is for each variant to ask (<see cref="Has(StageKind, IReadOnlyDictionary{string, int})"/>):
	/// a caller that decides what the module is for given values asks that, not this.
	/// </summary>
	public bool Has( StageKind stage ) => stages.Contains( stage ) || candidates.GetOrAdd( stage, EntryInSource );

	/// <summary>
	/// Whether the stage's entry shows with every combo at its first value or every one at its last, or its offline compile
	/// declared it: what the module is (a compute module, a mesh one), where <see cref="Has(StageKind)"/> also takes an entry
	/// only some values have.
	/// </summary>
	internal bool Found( StageKind stage ) => stages.Contains( stage );

	/// <summary>The same as <see cref="Has(StageKind)"/>: whether the stage can have its entry point for some combo values.</summary>
	public bool MayHave( StageKind stage ) => Has( stage );

	/// <summary>Whether it has a stage only some combo values can have, which neither end of the combos found.</summary>
	public bool HasConditionalStage => Enum.GetValues<StageKind>().Any( s => !stages.Contains( s ) && Has( s ) );

	readonly System.Collections.Concurrent.ConcurrentDictionary<StageKind, bool> candidates = new();

	/// <summary>
	/// The files besides its own text that can decide which stages it has, whatever the combos: every file it can include
	/// (<see cref="BindingNames"/>'s, by path). An offline compile records them, so an edit to one compiles it again.
	/// </summary>
	internal IReadOnlyCollection<string> StageSources()
	{
		BindingNames();
		return ScannedIncludes ?? (IReadOnlyCollection<string>)[];
	}

	/// <summary>Whether its text or a file it can include, read as <see cref="BindingNames"/> reads them, has the stage's entry.</summary>
	bool EntryInSource( StageKind stage )
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		bool Scan( string from, string text )
		{
			if ( HasEntry( stage, text.Split( '\n' ) ) ) return true;
			foreach ( var name in PassPreprocessor.IncludeNames( text ) )
			{
				if ( Include( from, name ) is { } include && seen.Add( include.Path ) && Scan( include.Path, include.Text ) ) return true;
			}

			return false;
		}

		return Scan( Path, Text );
	}

	/// <summary>
	/// Whether the stage has its entry point with these combo values: a material's depth pass can have no pixel stage
	/// (<c>#if</c> round its <c>MainPs</c>).
	/// </summary>
	public bool Has( StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		if ( !Has( stage ) ) return false;
		var all = ScratchValues( stage, values );
		return Derived( all, EntryRead( stage ), lines => HasEntry( stage, lines ), has => has ? "1" : "0", text => text == "1" );
	}

	static string EntryRead( StageKind stage ) => stage switch
	{
		StageKind.Vertex => "entry Vertex",
		StageKind.Pixel => "entry Pixel",
		StageKind.Compute => "entry Compute",
		StageKind.Task => "entry Task",
		StageKind.Mesh => "entry Mesh",
		_ => $"entry {stage}",
	};

	/// <summary>The combos a stage's code declares: those of its own block and the common code.</summary>
	public IReadOnlyList<PassCombo> Combos( StageKind stage ) => combos.TryGetValue( stage, out var list ) ? list : [];

	/// <summary>
	/// Whether a stage's <c>DynamicComboRule</c>s allow these combo values: <c>Requires1( D_X, a, b )</c> (with D_X set, each
	/// of the rest is true) and <c>Allow1( a, b )</c> (at most one is set). vfx compiles no other combination; drawing one
	/// takes the dynamic combo with every value at its first, as a compiled program's lookup does.
	/// </summary>
	public bool Allows( StageKind stage, IReadOnlyDictionary<string, int> values ) => Allows( rules, stage, values );

	/// <summary>
	/// Whether a stage's <c>StaticComboRule</c>s allow these combo values, as <see cref="Allows(StageKind, IReadOnlyDictionary{string, int})"/> reads its dynamic ones:
	/// tools_wireframe's <c>Allow1( S_MODE_DEPTH, S_TRANSLUCENT )</c> leaves a translucent material's depth pass opaque.
	/// </summary>
	public bool AllowsStatic( StageKind stage, IReadOnlyDictionary<string, int> values ) => Allows( staticRules, stage, values );

	static bool Allows( Dictionary<StageKind, List<(string Kind, string[] Arguments)>> rules, StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		if ( !rules.TryGetValue( stage, out var list ) ) return true;
		bool True( string expression ) => PassPreprocessor.Evaluate( expression, values ) is { } v && v != "0";
		foreach ( var (kind, arguments) in list )
		{
			if ( kind == "Requires1" && True( arguments[0] ) && !arguments.Skip( 1 ).All( True ) ) return false;
			if ( kind == "Allow1" && arguments.Count( True ) > 1 ) return false;
		}

		return true;
	}

	/// <summary>The entry point a stage compiles.</summary>
	public static string Entry( StageKind stage ) => stage switch { StageKind.Vertex => "MainVs", StageKind.Compute => "MainCs", StageKind.Task => "MainTs", StageKind.Mesh => "MainMs", _ => "MainPs" };

	sealed class CachedDependencies( HashSet<string> names, List<(string Path, string Hash)> includes )
	{
		public HashSet<string> Names { get; } = names;
		public List<(string Path, string Hash)> Includes { get; } = includes;
		public long CheckedAt = Environment.TickCount64;
		public readonly int Rechecks = System.Threading.Volatile.Read( ref rechecks );
	}

	readonly object renderStateDepsGate = new();
	CachedDependencies renderStateDeps;

	/// <summary>
	/// Names (features, combos, macros) that can affect any <c>RenderState</c> directive in the pixel stage or its
	/// includes, directly or through enclosing <c>#if</c>/<c>#define</c>/<c>#include</c> directives. Unrelated features
	/// cannot change render states and are excluded from preprocessing and lookup tables.
	/// </summary>
	internal HashSet<string> RenderStateDependencies()
	{
		CachedDependencies cached;
		lock ( renderStateDepsGate ) cached = renderStateDeps;
		if ( cached is not null && DependenciesCurrent( cached ) ) return cached.Names;

		var computed = ComputeRenderStateDependencies();
		lock ( renderStateDepsGate )
		{
			renderStateDeps = computed;
			return computed.Names;
		}
	}

	static bool DependenciesCurrent( CachedDependencies cached )
	{
		if ( cached.Rechecks != System.Threading.Volatile.Read( ref rechecks ) ) return false;
		var now = Environment.TickCount64;
		if ( now - System.Threading.Volatile.Read( ref cached.CheckedAt ) < IncludeCheckMs ) return true;
		if ( !cached.Includes.TrueForAll( i => PassCache.FileHash( i.Path ) == i.Hash ) ) return false;
		System.Threading.Volatile.Write( ref cached.CheckedAt, now );
		return true;
	}

	CachedDependencies ComputeRenderStateDependencies()
	{
		var macroDeps = new Dictionary<string, HashSet<string>>( StringComparer.Ordinal );
		var macroFiles = new Dictionary<string, HashSet<string>>( StringComparer.Ordinal );
		var includeEdges = new Dictionary<string, List<(string From, string[] Conditions)>>( StringComparer.OrdinalIgnoreCase );
		var needed = new HashSet<string>( StringComparer.Ordinal );
		var neededFiles = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var scanned = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var includes = new List<(string Path, string Hash)>();

		void AddMacroDep( string name, string file, IEnumerable<string> deps )
		{
			if ( !macroDeps.TryGetValue( name, out var set ) ) macroDeps[name] = set = new( StringComparer.Ordinal );
			set.UnionWith( deps );
			if ( !macroFiles.TryGetValue( name, out var files ) ) macroFiles[name] = files = new( StringComparer.OrdinalIgnoreCase );
			files.Add( file );
		}

		IEnumerable<string> Identifiers( string text )
		{
			foreach ( Match m in IdentifierToken().Matches( text ) ) yield return m.Value;
		}

		var queue = new Queue<(string Path, string Text)>();
		var rootPath = System.IO.Path.GetFullPath( Path );
		scanned.Add( rootPath );
		queue.Enqueue( (rootPath, StageText( StageKind.Pixel )) );

		while ( queue.Count > 0 )
		{
			var (file, raw) = queue.Dequeue();
			var conditions = new Stack<HashSet<string>>();
			conditions.Push( new( StringComparer.Ordinal ) );
			string[] ActiveConditions() => [.. conditions.SelectMany( c => c )];

			var comment = false;
			var rawLines = PassPreprocessor.Split( raw );
			for ( int i = 0; i < rawLines.Length; i++ )
			{
				var line = rawLines[i];
				while ( line.EndsWith( '\\' ) && i + 1 < rawLines.Length ) line = line[..^1] + rawLines[++i];

				var commented = comment;
				if ( comment || line.Contains( '/' ) ) PassPreprocessor.Code( line, ref comment );

				var trimmed = line.AsSpan().TrimStart();
				if ( commented || trimmed.IsEmpty || trimmed[0] != '#' )
				{
					if ( RenderStateLine().Match( line ) is { Success: true } rs )
					{
						needed.UnionWith( Identifiers( rs.Groups["value"].Value ) );
						needed.UnionWith( ActiveConditions() );
						neededFiles.Add( file );
					}
					continue;
				}

				var directive = trimmed[1..].TrimStart();
				var length = 0;
				while ( length < directive.Length && char.IsLetter( directive[length] ) ) length++;
				var word = PassPreprocessor.Directive( directive[..length] );
				if ( word is null ) continue;

				var rest = PassPreprocessor.StripComment( directive[length..] ).Trim();
				switch ( word )
				{
					case "if":
					case "ifdef":
					case "ifndef":
						conditions.Push( new( Identifiers( rest.ToString() ), StringComparer.Ordinal ) );
						break;
					case "elif":
						conditions.Peek().UnionWith( Identifiers( rest.ToString() ) );
						break;
					case "endif":
						if ( conditions.Count > 1 ) conditions.Pop();
						break;
					case "define":
						{
							var nameLen = 0;
							while ( nameLen < rest.Length && PassPreprocessor.IsWordChar( rest[nameLen] ) ) nameLen++;
							if ( nameLen == 0 ) break;
							var name = rest[..nameLen].ToString();
							var body = nameLen < rest.Length && char.IsWhiteSpace( rest[nameLen] ) ? rest[nameLen..].Trim().ToString() : "";
							AddMacroDep( name, file, Identifiers( body ).Concat( ActiveConditions() ) );
							break;
						}
					case "undef":
						{
							var nameLen = 0;
							while ( nameLen < rest.Length && PassPreprocessor.IsWordChar( rest[nameLen] ) ) nameLen++;
							if ( nameLen > 0 ) AddMacroDep( rest[..nameLen].ToString(), file, ActiveConditions() );
							break;
						}
					case "include":
						{
							if ( PassPreprocessor.IncludeName( rest ) is { } name && Include( file, name ) is { } found )
							{
								if ( !includeEdges.TryGetValue( found.Path, out var edges ) ) includeEdges[found.Path] = edges = [];
								edges.Add( (file, ActiveConditions()) );
								if ( scanned.Add( found.Path ) )
								{
									includes.Add( (found.Path, PassCache.FileHash( found.Path )) );
									queue.Enqueue( found );
								}
							}
							break;
						}
				}
			}
		}

		foreach ( var combo in Combos( StageKind.Pixel ) )
		{
			if ( combo.Feature is not null ) AddMacroDep( combo.Name, rootPath, [combo.Feature] );
		}

		// Fixed-point closure across #define/#undef dependencies and conditional #include edges.
		for ( var changed = true; changed; )
		{
			changed = false;
			foreach ( var file in neededFiles.ToArray() )
			{
				if ( !includeEdges.TryGetValue( file, out var edges ) ) continue;
				foreach ( var (from, conds) in edges )
				{
					changed |= neededFiles.Add( from );
					foreach ( var c in conds ) changed |= needed.Add( c );
				}
			}

			foreach ( var name in needed.ToArray() )
			{
				if ( macroDeps.TryGetValue( name, out var deps ) )
					foreach ( var dep in deps ) changed |= needed.Add( dep );
				if ( macroFiles.TryGetValue( name, out var files ) )
					foreach ( var f in files ) changed |= neededFiles.Add( f );
			}
		}

		return new CachedDependencies( needed, includes );
	}

	/// <summary>
	/// The render states the pixel stage sets with these combo and feature values, in order: each state's name and its
	/// value, evaluated (a number, or a constant's name such as <c>INV_SRC_ALPHA</c>). States whose value doesn't evaluate
	/// are left out.
	/// </summary>
	public IReadOnlyList<(string State, string Value)> RenderStates( IReadOnlyDictionary<string, int> values )
	{
		var all = ScratchValues( StageKind.Pixel, values, RenderStateDependencies() );
		return Derived<IReadOnlyList<(string, string)>>( all, "render states", lines =>
		{
			var states = new List<(string, string)>();
			foreach ( var line in lines )
			{
				var m = RenderStateLine().Match( line );
				if ( !m.Success ) continue;
				if ( PassPreprocessor.Evaluate( m.Groups["value"].Value, all ) is { } value ) states.Add( (m.Groups["state"].Value, value) );
			}

			return states;
		}, states => string.Join( '\n', states.Select( s => $"{s.Item1}\t{s.Item2}" ) ),
			text => text.Length == 0 ? [] : text.Split( '\n' ).Select( line => line.Split( '\t' ) ).Select( p => (p[0], p[1]) ).ToList() );
	}

	/// <summary>
	/// How the vertex stage expands the draw's primitives with these combo values (<c>ExpandPrimitives( LINES, 4,
	/// TRIANGLE_STRIP )</c>: what it expands, the vertices it runs for each, the topology they make), or null when it draws
	/// the vertices it's given.
	/// </summary>
	public (string From, int Vertices, string Topology)? Expansion( IReadOnlyDictionary<string, int> values )
	{
		var all = ScratchValues( StageKind.Vertex, values );
		return Derived<(string, int, string)?>( all, "expansion", lines =>
		{
			foreach ( var line in lines )
			{
				var m = ExpansionLine().Match( line );
				if ( m.Success ) return (m.Groups["from"].Value, int.Parse( m.Groups["vertices"].Value, CultureInfo.InvariantCulture ), m.Groups["topology"].Value);
			}

			return null;
		}, e => e is { } x ? $"{x.Item1}\t{x.Item2.ToString( CultureInfo.InvariantCulture )}\t{x.Item3}" : "",
			text => text.Split( '\t' ) is [var from, var vertices, var topology] ? (from, int.Parse( vertices, CultureInfo.InvariantCulture ), topology) : null );
	}

	/// <summary>What every stage's preprocessing starts with: <c>PROGRAM</c> and vfx's program numbers.</summary>
	internal static Dictionary<string, int> ProgramValues( StageKind stage ) => ProgramValues( stage, new Dictionary<string, int>( StringComparer.Ordinal ) );

	static Dictionary<string, int> ProgramValues( StageKind stage, Dictionary<string, int> all )
	{
		all["PROGRAM"] = stage switch { StageKind.Vertex => 1, StageKind.Compute => 6, StageKind.Task => 9, StageKind.Mesh => 10, _ => 2 };
		all[ShaderApi.Define] = ShaderApi.Level;
		all["VFX_PROGRAM_VS"] = 1;
		all["VFX_PROGRAM_PS"] = 2;
		all["VFX_PROGRAM_GS"] = 3;
		all["VFX_PROGRAM_HS"] = 4;
		all["VFX_PROGRAM_DS"] = 5;
		all["VFX_PROGRAM_CS"] = 6;
		all["VFX_PROGRAM_RS"] = 7;
		all["VFX_PROGRAM_RTX"] = 8;
		all["VFX_PROGRAM_TS"] = 9;
		all["VFX_PROGRAM_MS"] = 10;
		return all;
	}

	/// <summary>Whether any of the lines, comments left out, has the stage's entry point.</summary>
	static bool HasEntry( StageKind stage, IEnumerable<string> lines )
	{
		foreach ( var line in lines )
		{
			var comment = line.IndexOf( "//", StringComparison.Ordinal );
			var code = (comment >= 0 ? line[..comment] : line).TrimEnd( '\r' );
			if ( EntryLine( stage ).IsMatch( code ) || EntryDefinition( stage ).IsMatch( code ) ) return true;
		}

		return false;
	}

	static (int, int) Range( string text )
	{
		var parts = text.Split( "..", StringSplitOptions.TrimEntries );
		if ( parts.Length == 2 && int.TryParse( parts[0], CultureInfo.InvariantCulture, out var min ) && int.TryParse( parts[1], CultureInfo.InvariantCulture, out var max ) ) return (min, max);
		return (0, 1);
	}

	[GeneratedRegex( @"^\s*(?<kind>Dynamic|Static)Combo(?:FromFeature)?\(\s*(?<name>\w+)\s*,\s*(?<range>[^,)]+?)\s*(?:,\s*(?<feature>F_\w+))?\s*[,)]" )]
	private static partial Regex ComboLine();

	[GeneratedRegex( @"^\s*(?:Dynamic|(?<static>Static))ComboRule\(\s*(?<kind>Requires1|Allow1)\(\s*(?<args>.*?)\s*\)\s*\)\s*;" )]
	private static partial Regex RuleLine();

	[GeneratedRegex( @"^\s*Feature\(\s*(?<name>\w+)\s*,\s*(?<range>\d+\s*\.\.\s*\d+)" )]
	private static partial Regex FeatureLine();

	[GeneratedRegex( @"^\s*RenderState\(\s*(?<state>\w+)\s*,\s*(?<value>.*?)\s*\)\s*;" )]
	private static partial Regex RenderStateLine();

	[GeneratedRegex( @"^\s*GpuDrivenVariant\(\s*(?<condition>.*?)\s*\)\s*;" )]
	private static partial Regex GpuDrivenLine();

	[GeneratedRegex( @"^[ \t]*Mode\(\s*(?<name>\w+)\s*(?:,(?<args>[^)]*))?\)\s*;", RegexOptions.Multiline )]
	private static partial Regex ModeLine();

	// A converted module's mode, from its .shader's MODES block: // MODES: Depth( S_MODE_DEPTH );
	[GeneratedRegex( @"^[ \t]*//[ \t]*MODES:[ \t]*(?<name>\w+)[ \t]*\((?<args>[^)]*)\)", RegexOptions.Multiline )]
	private static partial Regex ModesComment();

	/// <summary>
	/// Whether a draw can set this combo: any but a mode's (<c>S_MODE_*</c>), and a mode's where a mode sets it, by naming it
	/// (<c>Mode( Depth, S_MODE_DEPTH );</c>, a converted module's <c>// MODES: Depth( S_MODE_DEPTH );</c>) or by being named
	/// for a static one and naming nothing (<c>Mode( Depth );</c>). One no mode sets (an include's S_MODE_DEPTH in a
	/// shader without a Depth mode) is 0 in every draw, as the engine reads modes (Borealis.Backend's PassModules).
	/// </summary>
	public bool Settable( string combo )
	{
		if ( !combo.StartsWith( "S_MODE_", StringComparison.Ordinal ) ) return true;
		var modes = Standalone ? Modes : ModesComment().Matches( Text ).Select( m => (m.Groups["name"].Value, m.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries )) ).ToList();
		foreach ( var (name, arguments) in modes )
		{
			if ( arguments.Contains( combo, StringComparer.Ordinal ) ) return true;
			if ( arguments.Length == 0 && combo == $"S_MODE_{name.ToUpperInvariant()}" && combos.Values.Any( l => l.Any( c => c.Static && c.Name == combo ) ) ) return true;
		}

		return false;
	}

	[GeneratedRegex( @"^\s*ExpandPrimitives\(\s*(?<from>\w+)\s*,\s*(?<vertices>\d+)\s*,\s*(?<topology>\w+)\s*\)\s*;" )]
	private static partial Regex ExpansionLine();

	static Regex EntryLine( StageKind stage ) => stage switch
	{
		StageKind.Vertex => VertexEntry(),
		StageKind.Compute => ComputeEntry(),
		StageKind.Task => TaskEntry(),
		StageKind.Mesh => MeshEntry(),
		_ => PixelEntry(),
	};

	/// <summary>A definition of the stage's entry point by name: a return type, the name and its parameters, not a call.</summary>
	static Regex EntryDefinition( StageKind stage ) => stage switch
	{
		StageKind.Vertex => VertexDefinition(),
		StageKind.Compute => ComputeDefinition(),
		StageKind.Task => TaskDefinition(),
		StageKind.Mesh => MeshDefinition(),
		_ => PixelDefinition(),
	};

	[GeneratedRegex( @"^\s*(?:\[[^\]]*\]\s*)*[A-Za-z_][\w<>:]*\s+MainVs\s*\([^;]*$" )]
	private static partial Regex VertexDefinition();

	[GeneratedRegex( @"^\s*(?:\[[^\]]*\]\s*)*[A-Za-z_][\w<>:]*\s+MainPs\s*\([^;]*$" )]
	private static partial Regex PixelDefinition();

	[GeneratedRegex( @"^\s*(?:\[[^\]]*\]\s*)*[A-Za-z_][\w<>:]*\s+MainCs\s*\([^;]*$" )]
	private static partial Regex ComputeDefinition();

	[GeneratedRegex( @"^\s*(?:\[[^\]]*\]\s*)*[A-Za-z_][\w<>:]*\s+MainTs\s*\([^;]*$" )]
	private static partial Regex TaskDefinition();

	[GeneratedRegex( @"^\s*(?:\[[^\]]*\]\s*)*[A-Za-z_][\w<>:]*\s+MainMs\s*\([^;]*$" )]
	private static partial Regex MeshDefinition();

	/// <summary>
	/// What decides a stage's code for these values: the module, the stage, the lines its compile sees with them (each active
	/// directive but the conditionals kept, so a define's value and an <c>#error</c> count; no <c>//</c> comments, blank lines
	/// or calls of macros defined empty, such as <c>RenderState</c>) and each value one of those lines names. Values that give the same key compile to the same code: a combo only a render state or an <c>#if</c> that picks
	/// the same lines reads changes nothing. Null when a condition doesn't evaluate here, which only the compile can tell.
	/// </summary>
	internal string CodeKey( StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		var all = ProgramValues( stage );
		foreach ( var (name, value) in values ) all[name] = value;
		List<string> lines;
		try
		{
			lines = PassPreprocessor.ActiveLines( Path, StageText( stage ), all, Include, directives: true );
		}
		catch ( FormatException )
		{
			return null;
		}

		var named = PassPreprocessor.Identifiers( lines );
		var key = new System.Text.StringBuilder( Path ).Append( '|' ).Append( stage ).Append( '|' );
		foreach ( var (name, value) in all.OrderBy( v => v.Key, StringComparer.Ordinal ) )
		{
			if ( named.Contains( name ) ) key.Append( name ).Append( '=' ).Append( value ).Append( ';' );
		}

		// A comment's no code: a block of render states keeps its own (// Multiply) without changing what compiles
		foreach ( var line in lines )
		{
			var comment = line.IndexOf( "//", StringComparison.Ordinal );
			var code = (comment >= 0 ? line.AsSpan( 0, comment ) : line.AsSpan()).Trim();
			if ( !code.IsEmpty ) key.Append( '\n' ).Append( code );
		}

		return CompileCache.Hash( key.ToString() );
	}

	/// <summary>
	/// The lines a stage's compile sees with these values (and the compiler's own defines among them), its includes' with
	/// them: what its globals' annotations are read from, so a global declared in two <c>#if</c> branches, of the module or of
	/// an include, takes the active one's.
	/// </summary>
	public string ActiveText( StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		var all = ProgramValues( stage );
		foreach ( var (name, value) in values ) all[name] = value;
		return string.Join( '\n', PassPreprocessor.ActiveLines( Path, StageText( stage ), all, Include ) );
	}

	/// <summary>
	/// The lines a stage's compile sees with these values, its includes' with them: what a material's texture inputs and
	/// processed textures are read from (<see cref="MaterialInputs"/>), as vfx reads them from the whole program.
	/// </summary>
	public IReadOnlyList<string> CompiledLines( StageKind stage, IReadOnlyDictionary<string, int> values ) => Lines( ScratchValues( stage, values ) );

	/// <summary>The includes a stage's compile with these values reads, by path: for tests that check <see cref="ScannedIncludes"/> holds them.</summary>
	internal IEnumerable<string> IncludesRead( StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		var all = ProgramValues( stage );
		foreach ( var (name, value) in values ) all[name] = value;
		return Preprocess( all ).Includes.Select( i => i.Path );
	}

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""vertex""\s*\)\s*\]" )]
	private static partial Regex VertexEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""pixel""\s*\)\s*\]" )]
	private static partial Regex PixelEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""compute""\s*\)\s*\]" )]
	private static partial Regex ComputeEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""amplification""\s*\)\s*\]" )]
	private static partial Regex TaskEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""mesh""\s*\)\s*\]" )]
	private static partial Regex MeshEntry();

	[GeneratedRegex( @"\b[A-Za-z_]\w*" )]
	private static partial Regex IdentifierToken();
}

/// <summary>A combo or feature: its name, range, whether it's static, and the feature a static combo follows.</summary>
public sealed record PassCombo( string Name, int Min, int Max, bool Static, string Feature );

/// <summary>
/// Just enough of the C preprocessor to tell which lines of a pass module a compile with given defines sees: <c>#if</c>,
/// <c>#ifdef</c>, <c>#ifndef</c>, <c>#elif</c>, <c>#else</c>, <c>#endif</c>, object-like <c>#define</c>s, and the
/// <c>#include</c>s it can find (with their include guards). An identifier nothing defines is 0, as in vfx's preprocessor.
/// </summary>
internal static partial class PassPreprocessor
{
	/// <summary>An include's path and text, given the including file and the name it includes; null when it isn't found.</summary>
	public delegate (string Path, string Text)? Includer( string from, string name );

	/// <remarks>With <paramref name="directives"/>, each active directive but the conditionals (<c>#define</c>, <c>#include</c>, <c>#error</c>, ...) is kept among the lines.</remarks>
	public static List<string> ActiveLines( string path, string text, IReadOnlyDictionary<string, int> values, Includer include = null, int capacity = 0, bool directives = false )
	{
		var defines = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var (name, value) in values ) defines[name] = value.ToString( CultureInfo.InvariantCulture );
		var lines = new List<string>( Math.Max( capacity, Split( text ).Length ) );
		Process( path, text, defines, include, lines, 0, directives ? new HashSet<string>( StringComparer.Ordinal ) : null );
		return lines;
	}

	/// <summary>Whether a line is one call of a macro in <paramref name="empty"/> (its arguments on the line, a <c>;</c> after it or not) and nothing else.</summary>
	static bool CallsEmpty( string line, HashSet<string> empty )
	{
		if ( empty.Count == 0 ) return false;
		var code = StripComment( line ).Trim().TrimEnd( ';' ).TrimEnd();
		var name = 0;
		while ( name < code.Length && IsWordChar( code[name] ) ) name++;
		if ( name == 0 || code.IsEmpty || code[^1] != ')' ) return false;
		var open = code[name..].TrimStart();
		if ( open.IsEmpty || open[0] != '(' || !empty.Contains( code[..name].ToString() ) ) return false;

		// The parenthesis the line ends with closes the call's
		var depth = 0;
		for ( int i = code.Length - open.Length; i < code.Length; i++ )
		{
			if ( code[i] == '(' ) depth++;
			else if ( code[i] == ')' && --depth == 0 ) return i == code.Length - 1;
		}

		return false;
	}

	/// <summary>Every identifier in the lines, outside <c>//</c> comments.</summary>
	public static HashSet<string> Identifiers( IEnumerable<string> lines )
	{
		var found = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var line in lines )
		{
			var comment = line.IndexOf( "//", StringComparison.Ordinal );
			var code = comment >= 0 ? line.AsSpan( 0, comment ) : line.AsSpan();
			for ( int i = 0; i < code.Length; )
			{
				if ( !(char.IsLetter( code[i] ) || code[i] == '_') )
				{
					// A number's letters (0x1F, 1.0f) are no name
					if ( char.IsDigit( code[i] ) ) while ( i < code.Length && (char.IsLetterOrDigit( code[i] ) || code[i] is '_' or '.') ) i++;
					else i++;
					continue;
				}

				var start = i;
				while ( i < code.Length && (char.IsLetterOrDigit( code[i] ) || code[i] == '_') ) i++;
				found.Add( code[start..i].ToString() );
			}
		}

		return found;
	}

	// With empty (the directives kept), the function-like macros defined now as nothing or an empty statement: a line that only
	// calls one (RenderState( ... ), DynamicCombo( ... ) under sbox/pass.slangh) is no code, and is left out
	static void Process( string path, string text, Dictionary<string, string> defines, Includer include, List<string> lines, int depth, HashSet<string> empty = null )
	{
		var directives = empty is not null;
		if ( depth > 32 ) return;

		// (this branch is active, some branch of this #if was taken, the enclosing block is active)
		var stack = new Stack<(bool Active, bool Taken, bool Parent)>();
		var active = true;
		// A /* still open: a line that starts in one is text, never a directive, as C takes comments out before directives
		var comment = false;
		var all = Split( text );
		for ( int i = 0; i < all.Length; i++ )
		{
			var line = all[i];
			while ( line.EndsWith( '\\' ) && i + 1 < all.Length ) line = line[..^1] + all[++i];

			var commented = comment;
			if ( comment || line.Contains( '/' ) ) Code( line, ref comment );

			var trimmed = line.AsSpan().TrimStart();
			if ( commented || trimmed.IsEmpty || trimmed[0] != '#' )
			{
				if ( active && !(directives && CallsEmpty( line, empty )) ) lines.Add( defines.ContainsKey( EntryRenamed ) ? RenameEntries( line, defines ) : line );
				continue;
			}

			var directive = trimmed[1..].TrimStart();
			var length = 0;
			while ( length < directive.Length && char.IsLetter( directive[length] ) ) length++;
			var word = Directive( directive[..length] );

			// Inside an inactive block only what nests or ends it counts
			if ( !active && word is not ("if" or "ifdef" or "ifndef" or "elif" or "else" or "endif") ) continue;
			if ( directives && active && word is not ("if" or "ifdef" or "ifndef" or "elif" or "else" or "endif") ) lines.Add( line );

			// Read in place: a module's lines with every include are preprocessed for each set of values a load meets
			var rest = StripComment( directive[length..] ).Trim();
			var named = defines.GetAlternateLookup<ReadOnlySpan<char>>();
			switch ( word )
			{
				case "if":
				case "ifdef":
				case "ifndef":
					{
						// Inside an inactive block it's never taken, so it isn't evaluated
						var condition = active && word switch
						{
							"ifdef" => named.ContainsKey( rest ),
							"ifndef" => !named.ContainsKey( rest ),
							_ => Truth( rest.ToString(), defines ),
						};
						stack.Push( (active && condition, condition, active) );
						active = active && condition;
						break;
					}
				case "elif":
					{
						if ( stack.Count == 0 ) break;
						var top = stack.Pop();
						var condition = top.Parent && !top.Taken && Truth( rest.ToString(), defines );
						stack.Push( (top.Parent && condition, top.Taken || condition, top.Parent) );
						active = top.Parent && condition;
						break;
					}
				case "else":
					{
						if ( stack.Count == 0 ) break;
						var top = stack.Pop();
						stack.Push( (top.Parent && !top.Taken, true, top.Parent) );
						active = top.Parent && !top.Taken;
						break;
					}
				case "endif":
					{
						if ( stack.Count == 0 ) break;
						active = stack.Pop().Parent;
						break;
					}
				case "define" when active:
					{
						// NAME, NAME value (^(\w+)(\s+(.*))?$), or a function-like NAME( defined as 1
						var name = 0;
						while ( name < rest.Length && IsWordChar( rest[name] ) ) name++;
						if ( name == 0 ) break;
						if ( name == rest.Length || char.IsWhiteSpace( rest[name] ) )
						{
							var defined = rest[..name].ToString();
							defines[defined] = name == rest.Length ? "1" : rest[name..].Trim().ToString();
							if ( Array.IndexOf( Entries, defined ) >= 0 ) defines[EntryRenamed] = "1";
							empty?.Remove( defined );
						}
						else if ( rest[name] == '(' )
						{
							var defined = rest[..name].ToString();
							defines[defined] = "1";
							if ( empty is not null )
							{
								var close = rest.IndexOf( ')' );
								var body = close < 0 ? "?" : rest[(close + 1)..].Trim();
								if ( body.IsEmpty || body is ";" ) empty.Add( defined );
								else empty.Remove( defined );
							}
						}
						break;
					}
				case "undef" when active:
					named.Remove( rest );
					empty?.Remove( rest.ToString() );
					break;
				case "include" when active && include is not null:
					{
						if ( IncludeName( rest ) is { } name && include( path, name ) is { } found ) Process( found.Path, found.Text, defines, include, lines, depth + 1, empty );
						break;
					}
			}
		}
	}

	/// <summary>An <c>#include</c>'s name, from what follows the word: <c>"name"</c> or <c>&lt;name&gt;</c> (<c>^["&lt;]([^"&gt;]+)["&gt;]</c>).</summary>
	internal static string IncludeName( ReadOnlySpan<char> rest )
	{
		if ( rest.Length < 3 || rest[0] is not ('"' or '<') ) return null;
		var end = rest[1..].IndexOfAny( '"', '>' );
		return end > 0 ? rest.Slice( 1, end ).ToString() : null;
	}

	/// <summary>
	/// The names of every <c>#include</c> in a text, active or not, read line by line as <see cref="ActiveLines"/> reads them:
	/// the includes it can follow with any values are among these.
	/// </summary>
	public static IEnumerable<string> IncludeNames( string text )
	{
		var all = Split( text );
		for ( int i = 0; i < all.Length; i++ )
		{
			var line = all[i];
			while ( line.EndsWith( '\\' ) && i + 1 < all.Length ) line = line[..^1] + all[++i];
			if ( Included( line ) is { } name ) yield return name;
		}
	}

	static string Included( string line )
	{
		var trimmed = line.AsSpan().TrimStart();
		if ( trimmed.IsEmpty || trimmed[0] != '#' ) return null;
		var directive = trimmed[1..].TrimStart();
		var length = 0;
		while ( length < directive.Length && char.IsLetter( directive[length] ) ) length++;
		return Directive( directive[..length] ) == "include" ? IncludeName( StripComment( directive[length..] ).Trim() ) : null;
	}

	static readonly string[] Entries = ["MainVs", "MainPs", "MainCs", "MainTs", "MainMs"];

	// Set once an entry point's name is a macro (vfx's #define MainPs Disabled for a mode with no pixel stage), so the lines
	// after it read the name it stands for, and its definition is no entry point
	const string EntryRenamed = "\0entry";

	static string RenameEntries( string line, Dictionary<string, string> defines )
	{
		foreach ( var entry in Entries )
		{
			if ( !defines.TryGetValue( entry, out var name ) || !line.Contains( entry, StringComparison.Ordinal ) ) continue;
			line = Regex.Replace( line, $@"\b{entry}\b", name );
			line = ShaderAttribute().Replace( line, "" );
		}

		return line;
	}

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""\w+""\s*\)\s*\]\s*" )]
	private static partial Regex ShaderAttribute();

	// Each text's lines, split once: a module's includes are preprocessed again for every combo values it's asked with
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, string[]> splits = new();

	internal static string[] Split( string text ) => splits.GetValue( text, static t => t.Replace( "\r\n", "\n" ).Split( '\n' ) );

	internal static ReadOnlySpan<char> StripComment( ReadOnlySpan<char> text )
	{
		var comment = text.IndexOf( "//" );
		if ( comment >= 0 ) text = text[..comment];
		var block = text.IndexOf( "/*" );
		return block >= 0 ? text[..block] : text;
	}

	/// <summary>
	/// A line's code without its comments and strings, appended to <paramref name="code"/> when given, following a block
	/// comment across lines: <paramref name="comment"/> is whether one is open at the line's start, then at its end.
	/// </summary>
	internal static void Code( ReadOnlySpan<char> line, ref bool comment, System.Text.StringBuilder code = null )
	{
		for ( int c = 0; c < line.Length; c++ )
		{
			if ( comment )
			{
				if ( line[c] == '*' && c + 1 < line.Length && line[c + 1] == '/' )
				{
					comment = false;
					c++;
				}

				continue;
			}

			if ( line[c] == '/' && c + 1 < line.Length && line[c + 1] == '/' ) break;
			if ( line[c] == '/' && c + 1 < line.Length && line[c + 1] == '*' )
			{
				comment = true;
				c++;
				continue;
			}

			if ( line[c] == '"' )
			{
				var close = line[(c + 1)..].IndexOf( '"' );
				c = close < 0 ? line.Length : c + 1 + close;
				continue;
			}

			code?.Append( line[c] );
		}
	}

	/// <summary>A directive's word as the string the switch reads, without making one; null for one it doesn't know.</summary>
	internal static string Directive( ReadOnlySpan<char> word ) => word switch
	{
		"if" => "if",
		"ifdef" => "ifdef",
		"ifndef" => "ifndef",
		"elif" => "elif",
		"else" => "else",
		"endif" => "endif",
		"define" => "define",
		"undef" => "undef",
		"include" => "include",
		_ => null,
	};

	/// <summary>What <c>\w</c> matches: letters, non-spacing marks, decimal digits and connector punctuation.</summary>
	internal static bool IsWordChar( char c ) => char.GetUnicodeCategory( c ) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
		or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.NonSpacingMark
		or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;

	static bool Truth( string expression, Dictionary<string, string> defines )
	{
		var value = new Parser( expression, defines, symbols: false ).Run();
		return value.Number is double d && d != 0;
	}

	/// <summary>
	/// A render state's value with combo and feature values: a number, or the name of the constant it picks
	/// (<c>F_X ? NONE : BACK</c>); null when it doesn't evaluate.
	/// </summary>
	public static string Evaluate( string expression, IReadOnlyDictionary<string, int> values )
	{
		var defines = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var (name, value) in values ) defines[name] = value.ToString( CultureInfo.InvariantCulture );

		try
		{
			var result = new Parser( expression, defines, symbols: true ).Run();
			return result.Symbol ?? result.Number?.ToString( "R", CultureInfo.InvariantCulture );
		}
		catch ( FormatException )
		{
			return null;
		}
	}

	/// <summary>
	/// Whether a condition (an <c>ActiveIf</c>'s) holds with these defines, which may name each other (<c>S_X</c> as
	/// <c>F_X</c>); a combo or feature nothing defines is 0. Null when it doesn't parse.
	/// </summary>
	public static bool? Holds( string expression, IReadOnlyDictionary<string, string> defines )
	{
		try
		{
			return new Parser( expression, new Dictionary<string, string>( defines, StringComparer.Ordinal ), symbols: false ).Run().IsTrue;
		}
		catch ( FormatException )
		{
			return null;
		}
	}

	/// <summary>A value: a number, or (render-state values) a constant's name.</summary>
	readonly record struct Value( double? Number, string Symbol )
	{
		public bool IsTrue => Number is double d ? d != 0 : Symbol is not null;
		public static Value Of( double d ) => new( d, null );
	}

	/// <summary>
	/// Precedence climbing over C's operators. Unknown identifiers are 0, or names when <c>symbols</c>. A define's value is
	/// parsed by a nested parser <paramref name="depth"/> deep: past <see cref="MaxExpansion"/> it's taken as a cycle.
	/// </summary>
	sealed class Parser( string text, Dictionary<string, string> defines, bool symbols, int depth = 0 )
	{
		/// <summary>Defines expanded inside one another before an expression counts as expanding without end.</summary>
		public const int MaxExpansion = 32;

		readonly List<string> tokens = Tokenize( text );
		int position;

		public Value Run()
		{
			var value = Ternary();
			if ( position != tokens.Count ) throw new FormatException( $"unexpected {tokens[position]} in {text}" );
			return value;
		}

		string Peek => position < tokens.Count ? tokens[position] : null;

		string Next() => position < tokens.Count ? tokens[position++] : throw new FormatException( $"{text} ends early" );

		static readonly string[][] Levels =
		[
			["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", ">", "<=", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"],
		];

		Value Ternary()
		{
			var condition = Binary( 0 );
			if ( Peek != "?" ) return condition;
			Next();
			var a = Ternary();
			if ( Next() != ":" ) throw new FormatException( $"no : in {text}" );
			var b = Ternary();
			return condition.IsTrue ? a : b;
		}

		Value Binary( int level )
		{
			if ( level == Levels.Length ) return Unary();
			var left = Binary( level + 1 );
			while ( Peek is { } op && Array.IndexOf( Levels[level], op ) >= 0 )
			{
				Next();
				var right = Binary( level + 1 );
				left = Apply( op, left, right );
			}

			return left;
		}

		static Value Apply( string op, Value a, Value b )
		{
			if ( op == "&&" ) return Value.Of( a.IsTrue && b.IsTrue ? 1 : 0 );
			if ( op == "||" ) return Value.Of( a.IsTrue || b.IsTrue ? 1 : 0 );
			if ( op is "==" or "!=" && (a.Symbol is not null || b.Symbol is not null) ) return Value.Of( (a.Symbol == b.Symbol && a.Number == b.Number) == (op == "==") ? 1 : 0 );
			var x = a.Number ?? 0;
			var y = b.Number ?? 0;
			return Value.Of( op switch
			{
				"|" => (long)x | (long)y,
				"^" => (long)x ^ (long)y,
				"&" => (long)x & (long)y,
				"==" => x == y ? 1 : 0,
				"!=" => x != y ? 1 : 0,
				"<" => x < y ? 1 : 0,
				">" => x > y ? 1 : 0,
				"<=" => x <= y ? 1 : 0,
				">=" => x >= y ? 1 : 0,
				"<<" => (long)x << (int)y,
				">>" => (long)x >> (int)y,
				"+" => x + y,
				"-" => x - y,
				"*" => x * y,
				"/" => y == 0 ? 0 : x / y,
				"%" => y == 0 ? 0 : x % y,
				_ => throw new FormatException( op ),
			} );
		}

		Value Unary()
		{
			var token = Next();
			switch ( token )
			{
				case "!": return Value.Of( Unary().IsTrue ? 0 : 1 );
				case "-": return Value.Of( -(Unary().Number ?? 0) );
				case "+": return Unary();
				case "~": return Value.Of( ~(long)(Unary().Number ?? 0) );
				case "(":
					{
						var inner = Ternary();
						if ( Next() != ")" ) throw new FormatException( $"unbalanced ( in {text}" );
						return inner;
					}
				case "defined":
					{
						var parenthesized = Peek == "(";
						if ( parenthesized ) Next();
						var name = Next();
						if ( parenthesized && Next() != ")" ) throw new FormatException( $"unbalanced defined( in {text}" );
						return Value.Of( defines.ContainsKey( name ) ? 1 : 0 );
					}
			}

			if ( char.IsDigit( token[0] ) || token[0] == '.' ) return Value.Of( Number( token ) );
			if ( token == "true" ) return Value.Of( 1 );
			if ( token == "false" ) return Value.Of( 0 );

			if ( defines.TryGetValue( token, out var definition ) )
			{
				if ( depth >= MaxExpansion ) throw new FormatException( $"{token} expands without end" );
				return new Parser( definition.Length == 0 ? "1" : definition, defines, symbols, depth + 1 ).Run();
			}

			// A combo or feature that isn't set is 0; any other name in a render state's value is one of its constants
			var combo = token.Length > 2 && token[1] == '_' && token[0] is 'D' or 'S' or 'F';
			return symbols && !combo ? new Value( null, token ) : Value.Of( 0 );
		}

		static double Number( string token )
		{
			if ( token.StartsWith( "0x", StringComparison.OrdinalIgnoreCase ) ) return long.Parse( token[2..].TrimEnd( 'u', 'U', 'l', 'L' ), NumberStyles.HexNumber, CultureInfo.InvariantCulture );
			var t = token.TrimEnd( 'u', 'U', 'l', 'L', 'f', 'F' );
			return double.Parse( t, NumberStyles.Float, CultureInfo.InvariantCulture );
		}

		static List<string> Tokenize( string text )
		{
			var tokens = new List<string>();
			int i = 0;
			while ( i < text.Length )
			{
				var c = text[i];
				if ( char.IsWhiteSpace( c ) ) { i++; continue; }
				if ( char.IsLetter( c ) || c == '_' )
				{
					var start = i;
					while ( i < text.Length && (char.IsLetterOrDigit( text[i] ) || text[i] == '_') ) i++;
					tokens.Add( text[start..i] );
					continue;
				}

				if ( char.IsDigit( c ) || (c == '.' && i + 1 < text.Length && char.IsDigit( text[i + 1] )) )
				{
					var start = i;
					while ( i < text.Length && (char.IsLetterOrDigit( text[i] ) || text[i] == '.') ) i++;
					tokens.Add( text[start..i] );
					continue;
				}

				var two = i + 1 < text.Length ? text.Substring( i, 2 ) : null;
				if ( two is "&&" or "||" or "==" or "!=" or "<=" or ">=" or "<<" or ">>" )
				{
					tokens.Add( two );
					i += 2;
					continue;
				}

				tokens.Add( c.ToString() );
				i++;
			}

			return tokens;
		}
	}
}
