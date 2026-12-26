using Borealis.Source2.Materials;
using Borealis.Shaders;
using Borealis.Slang;
using Borealis.ShaderRuntime;
using System.IO;
using System.Linq;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Fills a surface's material record from a compiled <c>.vmat</c>. Fields match their <c>[Source]</c> or a
/// VFX-prefixed name, including textures and render-state fields.
/// </summary>
internal sealed class ConvertedMaterial : SurfaceMaterial
{
	static readonly string[] Prefixes = ["g_t", "g_fl", "g_f", "g_v", "g_n", "g_b", ""];

	ConvertedMaterial( string shader, Borealis.Slang.MaterialLayout layout ) : base( shader, layout.Size, Described( layout ).Hash, Described( layout ).States )
	{
		ReadLayout( layout );
	}

	void ReadLayout( Borealis.Slang.MaterialLayout layout )
	{
		this.layout = layout;

		stateWords = new bool[(layout.Size + 3) / 4];
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsFeature && field.RenderStates is not { Count: > 0 } ) continue;
			for ( int at = field.Offset / 4; at < (field.Offset + field.Size + 3) / 4 && at < stateWords.Length; at++ ) stateWords[at] = true;
		}
	}

	Borealis.Slang.MaterialLayout layout;
	bool[] stateWords;

	private protected override bool AffectsState( int offset ) => offset < 0 || offset / 4 >= stateWords.Length || stateWords[offset / 4];

	/// <summary>
	/// Writes the components of <paramref name="value"/> to each numeric field matched by source or VFX name. Returns
	/// false if no field matches.
	/// </summary>
	public bool Set( string variable, ReadOnlySpan<float> value )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture || !Fills( field, variable ) ) continue;
			found = true;
			WriteNumericField( field, value );
		}

		return found;
	}

	void WriteNumericField( MaterialField field, ReadOnlySpan<float> value )
	{
		for ( int i = 0; i < field.Components && i < value.Length; i++ )
		{
			if ( field.Kind == MaterialFieldKind.Float ) SetFloat( field.Offset + i * 4, value[i] );
			else SetInt( field.Offset + i * 4, field.Kind == MaterialFieldKind.Bool ? (value[i] != 0 ? 1 : 0) : (int)MathF.Round( value[i] ) );
		}
	}

	/// <summary>Set the texture fields a shader variable (<c>g_tColor</c>) fills, as <see cref="Set(string, ReadOnlySpan{float})"/> does values.</summary>
	public bool Set( string variable, GpuTexture texture )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture || !Fills( field, variable ) || !Takes( field, texture ) ) continue;
			found = true;
			SetTexture( field.Offset, texture, field.Srgb );
		}

		return found;
	}

	/// <summary>
	/// Writes an integer to each matching numeric field, converting to float or bool as needed. Returns false if no
	/// field matches.
	/// </summary>
	public bool Set( string variable, int value )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture || !Fills( field, variable ) ) continue;
			found = true;
			if ( field.Kind == MaterialFieldKind.Float ) SetFloat( field.Offset, value );
			else SetInt( field.Offset, field.Kind == MaterialFieldKind.Bool ? (value != 0 ? 1 : 0) : value );
		}

		return found;
	}

	/// <summary>
	/// Restores matching texture fields from the material file or their unset defaults when a texture override is
	/// cleared.
	/// </summary>
	public void ResetTexture( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture || !Fills( field, variable ) ) continue;
			var own = File is { } file && Lookup( layout, field, file.Textures, out _ ) is { } path && textureLoader?.Invoke( variable, path ) is { } loaded && Takes( field, loaded ) ? loaded : null;
			SetTexture( field.Offset, own ?? (field.Kind == MaterialFieldKind.Texture2D ? unsetFill : null), field.Srgb );
		}
	}

	Func<string, string, GpuTexture> textureLoader;

	GpuTexture unsetFill;

	/// <summary>The texture of the first texture field a shader variable (<c>g_tColor</c>) fills, or null.</summary>
	public GpuTexture Texture( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture && Fills( field, variable ) ) return GetTexture( field.Offset );
		}

		return null;
	}

	/// <summary>Returns the first float component of the first matching field, or null.</summary>
	internal float? FloatValue( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.Kind == MaterialFieldKind.Float && Fills( field, variable ) ) return GetFloat( field.Offset );
		}

		return null;
	}

	/// <summary>Returns the integer value of the first field sourced from the feature, or null.</summary>
	internal int? FeatureValue( string feature )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture && field.Kind != MaterialFieldKind.Float && string.Equals( field.Source, feature, StringComparison.OrdinalIgnoreCase ) ) return GetInt( field.Offset );
		}

		return null;
	}

	/// <summary>Cube fields require a non-array cube. A 2D field can use a cube's 2D view.</summary>
	static bool Takes( MaterialField field, GpuTexture texture ) => field.Kind != MaterialFieldKind.TextureCube || texture is null || (texture.IsCube && !texture.IsArray);

	/// <summary>
	/// Every 2D texture field nothing has set takes <paramref name="texture"/>: a material made in code, as native makes one.
	/// A cube field left unset reads black (<c>MaterialTextureCube</c>).
	/// </summary>
	public void FillUnsetTextures( GpuTexture texture )
	{
		unsetFill = texture;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.Kind == MaterialFieldKind.Texture2D && GetTexture( field.Offset ) is null ) SetTexture( field.Offset, texture, field.Srgb );
		}
	}

	IReadOnlyDictionary<string, int> featuresSet;

	/// <summary>The surface's feature rules for the material's shader (<see cref="RulesFor"/>), applied to its feature values.</summary>
	FeatureRules rules = FeatureRules.None;

	/// <summary>
	/// Applies code overrides to the file's features before resolving the surface's feature rules. Removing an override
	/// restores the file value or zero.
	/// </summary>
	public void SetFeatures( IReadOnlyDictionary<string, int> features )
	{
		var values = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in File?.Ints ?? new Dictionary<string, int>() )
		{
			if ( name.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) ) values[name] = value;
		}

		foreach ( var (name, value) in features ?? new Dictionary<string, int>() ) values[name] = value;
		rules.ApplyInPlace( values );

		Span<float> one = stackalloc float[1];
		foreach ( var (name, _) in featuresSet ?? new Dictionary<string, int>() )
		{
			if ( values.ContainsKey( name ) ) continue;
			one[0] = 0;
			Set( name, one );
		}

		foreach ( var (name, value) in values )
		{
			one[0] = value;
			Set( name, one );
		}

		featuresSet = features is { Count: > 0 } ? new Dictionary<string, int>( features, StringComparer.OrdinalIgnoreCase ) : null;

		var twoSided = Backfaces( values );
		if ( TwoSided != twoSided ) TwoSided = twoSided;
	}

	/// <summary>All materials using a compiled layout share its hash and render-state fields.</summary>
	static (uint Hash, SurfaceStateLayout States) Described( Borealis.Slang.MaterialLayout layout ) =>
		described.GetValue( layout, static l => new Tuple<uint, SurfaceStateLayout>( l.Hash(), l.States() ) ).ToValueTuple();

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Borealis.Slang.MaterialLayout, Tuple<uint, SurfaceStateLayout>> described = new();

	IReadOnlyDictionary<string, bool> moduleAttributes;
	SurfaceMaterialMetadata metadata;

	/// <summary>Materials with matching features share the boolean attributes declared by the module.</summary>
	private protected override bool? ModuleAttribute( string name )
	{
		var declared = Volatile.Read( ref moduleAttributes );
		if ( declared is null ) Volatile.Write( ref moduleAttributes, declared = metadata?.ResolveAttributes( File?.Ints ) ?? DeclaredAttributes( Shader, File?.Ints ) );
		return declared.TryGetValue( name, out var value ) ? value : null;
	}

	static readonly Dictionary<string, (PassModule Module, Dictionary<string, bool> Attributes)> declaredAttributes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Only feature names referenced by the module or its includes can affect the cached attributes.</summary>
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, HashSet<string>> namedFeatures = new();

	static HashSet<string> NamedFeatures( PassModule module ) => namedFeatures.GetValue( module, static m =>
		new HashSet<string>( m.BindingNames().Where( n => n.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) ), StringComparer.OrdinalIgnoreCase ) );

	static Dictionary<string, bool> DeclaredAttributes( string path, IReadOnlyDictionary<string, int> ints )
	{
		var module = ModuleOf( path );
		var named = module is null ? null : NamedFeatures( module );
		var features = new SortedDictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in ints ?? new Dictionary<string, int>() )
		{
			if ( name.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) && (named is null || named.Contains( name )) ) features[name] = value;
		}

		var key = path + "|" + string.Join( ",", features.Select( f => $"{f.Key}={f.Value}" ) );
		lock ( declaredAttributes )
		{
			if ( declaredAttributes.TryGetValue( key, out var known ) && ReferenceEquals( known.Module, module ) ) return known.Attributes;
		}

		var attributes = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
		if ( module is not null )
		{
			foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, features ) )
			{
				if ( kind == "Bool" && value is [var first, ..] ) attributes.TryAdd( name, first != 0 );
			}
		}

		lock ( declaredAttributes ) declaredAttributes[key] = (module, attributes);
		return attributes;
	}

	bool Fills( MaterialField field, string variable )
	{
		if ( field.Source is { } source && string.Equals( source, variable, StringComparison.OrdinalIgnoreCase ) ) return true;
		foreach ( var prefix in Prefixes )
		{
			if ( variable.Length != prefix.Length + field.Name.Length || !variable.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) || !variable.EndsWith( field.Name, StringComparison.OrdinalIgnoreCase ) ) continue;

			// A field without [Source] still matches its VFX name when another field claims the variable.
			return field.Source is null || !IsSource( variable );
		}

		return field.IsTexture && field.Source is null && Numbered( layout, field, variable );
	}

	/// <summary>Whether a field's <c>[Source]</c> is <paramref name="variable"/>.</summary>
	bool IsSource( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			if ( string.Equals( layout.Fields[f].Source, variable, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}

	/// <summary>Matches numbered texture variables such as <c>g_tColor2</c> to the field for <c>g_tColor</c>.</summary>
	static bool Numbered( Borealis.Slang.MaterialLayout layout, MaterialField field, string variable )
	{
		// g_t + the name, the first of its names
		var stem = Names( field )[0];
		if ( variable.Length <= stem.Length || !variable.StartsWith( stem, StringComparison.OrdinalIgnoreCase ) ) return false;
		for ( int i = stem.Length; i < variable.Length; i++ )
		{
			if ( !char.IsAsciiDigit( variable[i] ) ) return false;
		}

		// A second texture (WorldVertexTransition's Color2) owns its binding. Only use
		// the legacy numbered alias when the surface has no field for that name.
		foreach ( var other in layout.Fields )
		{
			if ( other.IsTexture && (string.Equals( other.Source, variable, StringComparison.OrdinalIgnoreCase )
				|| string.Equals( Names( other )[0], variable, StringComparison.OrdinalIgnoreCase )) )
				return false;
		}

		return true;
	}

	/// <summary>The source material, including texture variables this surface does not read.</summary>
	public MaterialFile File { get; private set; }

	/// <summary>
	/// One whose compiled material doesn't set <c>NeedsLightProbe</c> itself, unless the material reads no baked light from a
	/// probe (<c>UsesBakedLightingFromProbe</c> off, as its <c>.shader</c> material or module has it): a surface's own
	/// <see cref="SurfaceMaterial.NeedsLightProbe"/> is always on. Without the attribute the engine reads the compiled shader,
	/// which holds only flags its surface declares, not inferred ones (blendable's, glass's).
	/// </summary>
	internal override bool NeedsUnflaggedLightProbe => File is { Shader.Length: > 0 } file && file.IntAttributes?.ContainsKey( "NeedsLightProbe" ) != true
		&& Attribute( "UsesBakedLightingFromProbe", true );

	/// <summary>
	/// Checks feature ranges and blend support. When a source shader is supplied, only blend features that select
	/// code in that shader count.
	/// </summary>
	public static bool Accepts( CompiledShader compiled, MaterialFile file, ShaderFile shader = null )
	{
		var blends = false;
		foreach ( var field in compiled.Material.Fields )
		{
			if ( field.Source is not { } source || !source.StartsWith( "F_", StringComparison.Ordinal ) ) continue;
			var value = file.Value( source ) is { Length: > 0 } v ? v[0] : 0;
			if ( (field.Min is { } min && value < min) || (field.Max is { } max && value > max) ) return false;
			blends |= source is "F_TRANSLUCENT" or "F_ADDITIVE_BLEND";
		}

		// A translucent material converts only to a surface that reads its translucency features
		return blends || !Blended( file, shader );
	}

	/// <summary>A blend feature inherited from another shader only counts if this shader selects code with it.</summary>
	static bool Blended( MaterialFile file, ShaderFile shader )
	{
		bool Set( string feature ) => file.Value( feature ) is [> 0, ..] && (shader is null || shader.FeatureSelectsCode( shader.FeatureIndex( feature ) ));
		return Set( "F_TRANSLUCENT" ) || Set( "F_ADDITIVE_BLEND" );
	}

	public static ConvertedMaterial Create( CompiledShader compiled, MaterialFile file, string name, Func<string, GpuTexture> loadTexture )
		=> Create( compiled, file, name, ( _, texture ) => loadTexture( texture ) );

	/// <summary>
	/// <see cref="Create(CompiledShader, MaterialFile, string, Func{string, GpuTexture})"/> with each texture by the shader
	/// variable the file names it for as well as its path.
	/// </summary>
	internal static ConvertedMaterial Create( CompiledShader compiled, MaterialFile file, string name, Func<string, string, GpuTexture> loadTexture )
	{
		var material = new ConvertedMaterial( compiled.Path, compiled.Material ) { DisplayName = name, File = file, metadata = compiled.Metadata, rules = RulesFor( compiled, file.Shader ), textureLoader = loadTexture };
		material.Apply( file, loadTexture );
		return material;
	}

	/// <summary>Reloads file values and textures in place, then reapplies feature overrides. Call between frames.</summary>
	public void Reload( CompiledShader compiled, MaterialFile file, Func<string, GpuTexture> loadTexture )
		=> Reload( compiled, file, RulesFor( compiled, file.Shader ), loadTexture );

	internal void Reload( CompiledShader compiled, MaterialFile file, FeatureRules rules, Func<string, GpuTexture> loadTexture )
	{
		metadata = compiled.Metadata;
		var described = Described( compiled.Material );
		if ( Shader != compiled.Path || LayoutHash != described.Hash || RecordSize != compiled.Material.Size )
		{
			ReadLayout( compiled.Material );
			ChangeLayout( compiled.Path, layout.Size, described.Hash, described.States );
		}
		File = file;
		this.rules = rules;
		textureLoader = ( _, texture ) => loadTexture( texture );
		Volatile.Write( ref moduleAttributes, null );
		InvalidateVertexAnimation();
		Apply( file, ( _, texture ) => loadTexture( texture ), reload: true );
		if ( featuresSet is { } features ) SetFeatures( features );
	}

	/// <summary>
	/// Writes the material file to the record. On reload, missing fields and textures return to their initial values.
	/// </summary>
	void Apply( MaterialFile file, Func<string, string, GpuTexture> loadTexture, bool reload = false )
	{
		var features = rules.IsEmpty ? null : rules.Apply( file.Ints );

		foreach ( var field in layout.Fields )
		{
			if ( field.IsTexture )
			{
				if ( Lookup( layout, field, file.Textures, out var variable ) is { } texture && loadTexture( variable, texture ) is { } loaded && Takes( field, loaded ) ) SetTexture( field.Offset, loaded, field.Srgb );
				else if ( reload && GetTexture( field.Offset ) is not null ) SetTexture( field.Offset, null, field.Srgb );
				continue;
			}

			var value = field.Source == "ShaderVersion" ? new float[] { file.ShaderVersion } : Value( field, file ) ?? field.Default;
			if ( features is not null && field.Source is { } feature && file.Value( feature ) is not null && features.TryGetValue( feature, out var ruled ) ) value = [ruled];
			if ( value is null )
			{
				if ( !reload ) continue;
				value = new float[field.Components];
			}

			WriteNumericField( field, value );
		}

		// Two-sided whether or not the surface has a field for it: no shader has to declare F_RENDER_BACKFACES
		TwoSided = Backfaces( features ?? file.Ints );
	}

	/// <summary>Whether feature values turn <c>F_RENDER_BACKFACES</c> on.</summary>
	static bool Backfaces( IReadOnlyDictionary<string, int> values )
	{
		foreach ( var (name, value) in values ?? new Dictionary<string, int>() )
			if ( string.Equals( name, BackendMaterial.RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) return value != 0;
		return false;
	}

	/// <summary>
	/// Reads the module's feature rules for the shader's entry in its <c>[Source]</c> list. An unlisted shader uses the
	/// first entry.
	/// </summary>
	internal static FeatureRules RulesFor( CompiledShader compiled, string shader )
	{
		var index = compiled.Material.Fields.FirstOrDefault( f => f.ShaderNames is not null ) is { ShaderNames: { } names } ? Math.Max( 0, ShaderIndex( names, shader ) ) : 0;
		if ( compiled.Metadata is { Rules.Length: > 0 } metadata ) return metadata.Rules[Math.Min( index, metadata.Rules.Length - 1 )];
		return ModuleOf( compiled.Path ) is { } module ? FeatureRuleCompiler.Read( module, index ) : FeatureRules.None;
	}

	static readonly Dictionary<string, (DateTime Written, PassModule Module)> modules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Read the module of the surface at <paramref name="path"/> ahead of its first material (<see cref="SurfaceShaders.Warm"/>).</summary>
	internal static void WarmModule( string path )
	{
		if ( PrecompiledShaderArchive.IsCompiled( PrecompiledSurfaceShaders.PathOf( path ) ) ) PrecompiledSurfaceShaders.Load( path );
		else ModuleOf( path );
	}

	/// <summary>Whether the module of the surface at <paramref name="path"/> is read and current, for tests.</summary>
	internal static bool HasModule( string path )
	{
		if ( PrecompiledSurfaceShaders.Contains( path ) ) return true;
		lock ( modules ) return modules.TryGetValue( path, out var known ) && System.IO.File.Exists( path ) && known.Written == System.IO.File.GetLastWriteTimeUtc( path );
	}

	/// <summary>
	/// A surface's module (its material inputs generated from its struct, <see cref="SurfaceDeclarations"/>), read again when
	/// its file changes; null when it isn't a surface (or there's no file).
	/// </summary>
	static PassModule ModuleOf( string path )
	{
		if ( string.IsNullOrEmpty( path ) || !System.IO.File.Exists( path ) ) return null;
		var written = System.IO.File.GetLastWriteTimeUtc( path );
		lock ( modules )
		{
			if ( modules.TryGetValue( path, out var known ) && known.Written == written ) return known.Module;
		}

		var text = System.IO.File.ReadAllText( path );
		var module = ShaderDeclaration.Parse( text ).HasMaterial ? PassModule.FromText( Path.GetFullPath( path ), text, [Path.GetDirectoryName( Path.GetFullPath( path ) )] ) : null;
		if ( module is not null ) module.DerivedCacheFolder = KeptReadsFolder();
		lock ( modules ) modules[path] = (written, module);
		return module;
	}

	/// <summary>
	/// The first device supplies the cache folder for material attributes and feature rules. Null keeps them in memory.
	/// </summary>
	internal static Func<string> ReadsFolder { get; set; }

	static string KeptReadsFolder()
	{
		try
		{
			return ReadsFolder?.Invoke();
		}
		catch ( InvalidOperationException )
		{
			// No content folder to keep them beside
			return null;
		}
	}

	static float[] Value( MaterialField field, MaterialFile file )
	{
		if ( field.ShaderNames is { } names ) return ShaderIndex( names, file.Shader ) is var index and >= 0 ? [index] : null;
		if ( field.Source is { } source ) return file.Value( source );
		foreach ( var name in Names( field ) )
		{
			if ( file.Value( name ) is { } value ) return value;
		}

		return null;
	}

	/// <summary>Caches VFX-prefixed names per field across materials that share the layout.</summary>
	static string[] Names( MaterialField field ) => fieldNames.GetValue( field, static f => Array.ConvertAll( Prefixes, p => p + f.Name ) );

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MaterialField, string[]> fieldNames = new();

	/// <summary>Where a material's <c>.shader</c> (<c>shaders/generic.shader</c>) is in a <c>[Source( "Shader: ..." )]</c> list; -1 when it isn't.</summary>
	static int ShaderIndex( IReadOnlyList<string> names, string shader )
	{
		if ( shader is null ) return -1;
		var name = Path.GetFileNameWithoutExtension( shader.Replace( '\\', '/' ) );
		for ( int i = 0; i < names.Count; i++ )
		{
			if ( string.Equals( names[i], name, StringComparison.OrdinalIgnoreCase ) ) return i;
		}

		return -1;
	}

	/// <summary>The textures <paramref name="file"/> gives this material's texture fields, by path: what <see cref="Reload(CompiledShader, MaterialFile, FeatureRules, Func{string, GpuTexture})"/> loads.</summary>
	internal IEnumerable<string> TexturesTaken( MaterialFile file )
		=> TexturesTaken( layout, file );

	internal static IEnumerable<string> TexturesTaken( Borealis.Slang.MaterialLayout layout, MaterialFile file )
	{
		foreach ( var field in layout.Fields )
		{
			if ( field.IsTexture && Lookup( layout, field, file.Textures, out _ ) is { } texture ) yield return texture;
		}
	}

	// The texture a field takes from a file's textures, with the variable that names it
	static string Lookup( Borealis.Slang.MaterialLayout layout, MaterialField field, IReadOnlyDictionary<string, string> textures, out string variable )
	{
		variable = field.Source;
		if ( variable is not null ) return textures.TryGetValue( variable, out var named ) ? named : null;
		foreach ( var name in Names( field ) )
		{
			variable = name;
			if ( textures.TryGetValue( name, out var texture ) ) return texture;
		}

		// A numbered variant of it (g_tColor2), where the material's shader declared that one
		foreach ( var (numbered, texture) in textures )
		{
			variable = numbered;
			if ( Numbered( layout, field, numbered ) ) return texture;
		}

		variable = null;
		return null;
	}
}
