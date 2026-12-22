using System.IO;

namespace Borealis.Shaders;

/// <summary>
/// A readable shader whose GPU record layout is incompatible. Only a prepared replacement can draw.
/// </summary>
public sealed class ShaderOutdatedException( string message ) : IOException( message );

internal enum ShaderLoadAction
{
	Load,
	ConvertPreBorealis,
	Unsupported
}

/// <summary>
/// A shader description shared by precompiled modules and optional content-format readers: its modes, features and
/// programs. Legacy static combos are supplied on demand by the reader (<see cref="ShaderProgram.LoadCombo"/>).
/// </summary>
public sealed class ShaderFile
{
	/// <summary>Oldest VCS version read (<c>VFX_VCS_VERSION_MIN_SUPPORTED</c>).</summary>
	public const int MinVcsVersion = 65;

	/// <summary>Newest VCS version read (<c>VFX_VCS_VERSION</c>).</summary>
	public const int MaxVcsVersion = 69;

	/// <summary>
	/// The VCS version from which <c>SpecializedConstant()</c> has no cap and the renderer's switches take the reserved
	/// specialization ids (<c>VFX_VCS_VERSION_SPECIALIZATION_RESERVED_IDS</c>); older files have them at 68 and 120.
	/// </summary>
	public const int ReservedSpecializationIdsVcsVersion = 69;


	/// <summary>The shared GPU record layout. Raise only when existing SPIR-V can no longer read the structs
	/// the renderer writes. Compiler, optimizer, header, shader logic and file-format changes are not ABI changes.</summary>
	public const int AbiVersion = 4;

	// Only Source 2 wrote these pre-Borealis layouts (original, structured buffers, light modulators).
	// A different archive format or an unknown ABI never grants permission to compile source.
	internal static ShaderLoadAction Compatibility( int abi, bool source2 = false ) => (AbiVersion, abi, source2) switch
	{
		(4, 4, _ ) => ShaderLoadAction.Load,
		(4, 1 or 2 or 3, true ) => ShaderLoadAction.ConvertPreBorealis,
		_ => ShaderLoadAction.Unsupported
	};

	/// <summary>Source 2 writer version, independent of executable compatibility (<c>VFX_SHADER_RESOURCE_VERSION</c>).</summary>
	public const int ResourceVersion = 4;

	/// <summary>A name for messages: the path it was loaded from, if any.</summary>
	public string Name { get; }

	/// <summary>The VCS version it was written with.</summary>
	public int VcsVersion { get; internal set; }

	/// <summary>The shader's <c>HEADER</c> version.</summary>
	public int Version { get; internal set; }

	/// <summary>Its modes.</summary>
	public IReadOnlyList<ShaderMode> Modes { get; internal set; }

	/// <summary>Programs by <see cref="ShaderProgramType"/>; null where it has none.</summary>
	public ShaderProgram[] Programs { get; } = new ShaderProgram[9];

	/// <summary>The features program, whose static combos are the material's <c>F_*</c> features.</summary>
	public ShaderProgram Features => Programs[(int)ShaderProgramType.Features];

	/// <summary>A program, or null.</summary>
	public ShaderProgram this[ShaderProgramType type] => Programs[(int)type];

	/// <summary>
	/// Why its programs can't be drawn as they are (an older engine compiled them for other bindings), or null. Only
	/// content readers that explicitly allow outdated shaders read such a file: its modes, features, combos and variables
	/// are as written, and its stages can be compiled again from <see cref="EmbeddedSource"/>.
	/// </summary>
	public string Outdated { get; internal set; }

	// Identity of the downloaded artifact before source conversion. Only needed for incompatible Source 2 shaders.
	internal string PackageIdentity { get; set; }

	internal Lazy<(IReadOnlyDictionary<string, string> Source, string Problem)> EmbeddedSourceReader = new( () => (null, null) );

	/// <summary>
	/// The source the compiler embedded for each program (a package's shader; core shaders have none), by program name
	/// (<c>VFX_PROGRAM_VS</c>, <c>VFX_PROGRAM_PS</c>, <c>VFX_PROGRAM_CS</c>, ...): the <c>.shader</c>'s text with the other
	/// programs' blocks blanked, its own includes expanded and the engine's kept. Null when there's none, or when it's there
	/// but can't be read (<see cref="EmbeddedSourceProblem"/>).
	/// </summary>
	public IReadOnlyDictionary<string, string> EmbeddedSource => EmbeddedSourceReader.Value.Source;

	/// <summary>
	/// Why a file that has an embedded source block gives no <see cref="EmbeddedSource"/>: the block is empty, isn't the
	/// compiler's JSON (a damaged file), or names no program. Null when there's no block at all (an older compiler's file, or
	/// one that left it out) and when the source reads.
	/// </summary>
	public string EmbeddedSourceProblem => EmbeddedSourceReader.Value.Problem;

	/// <summary>
	/// Whether there's no compiled file: a shader with only a Slang module (<see cref="FromModule"/>), whose stages only its
	/// module can make.
	/// </summary>
	public bool ModuleOnly { get; }

	internal ShaderFile( string name ) => Name = name;

	ShaderFile( string name, IReadOnlyList<ShaderMode> modes, ShaderCombo[] features, IEnumerable<(ShaderProgramType Type, ShaderCombo[] Static, ShaderCombo[] Dynamic)> programs, Func<IReadOnlyDictionary<string, bool>> attributes )
	{
		Name = name;
		Modes = modes;
		ModuleOnly = true;
		moduleAttributes = attributes is null ? null : new( attributes );
		Programs[(int)ShaderProgramType.Features] = new ShaderProgram( this, ShaderProgramType.Features, features, [] );
		foreach ( var (type, statics, dynamics) in programs ) Programs[(int)type] = new ShaderProgram( this, type, statics, dynamics );
	}

	/// <summary>
	/// A shader with only a Slang module, no <c>.shader_c</c>: what its module declares (modes, features, each stage's static
	/// and dynamic combos), as a compiled file would say it, for <see cref="ShaderLibrary"/> to find it by and its module to
	/// draw. Vertex, pixel and compute programs only (a module's task and mesh stages have none). See
	/// docs/reference/borealis-pass-modules.md. <paramref name="attributes"/>: what the module declares with
	/// <c>BoolAttribute( name, value )</c> for no feature values, read when first asked (<see cref="ModuleAttribute"/>), as there
	/// are no compiled combos to export them.
	/// </summary>
	public static ShaderFile FromModule( string name, IReadOnlyList<ShaderMode> modes, ShaderCombo[] features, IEnumerable<(ShaderProgramType Type, ShaderCombo[] Static, ShaderCombo[] Dynamic)> programs, Func<IReadOnlyDictionary<string, bool>> attributes = null )
		=> new( name, modes, features, programs, attributes );

	readonly Lazy<IReadOnlyDictionary<string, bool>> moduleAttributes;

	/// <summary>
	/// A shader with only a module (<see cref="ModuleOnly"/>): the bool attribute its module declares for no feature values,
	/// null when it declares none or this isn't such a shader. A compiled shader's are in its static combos
	/// (<see cref="StaticCombo.Attributes"/>).
	/// </summary>
	public bool? ModuleAttribute( string name ) => moduleAttributes?.Value is { } declared && declared.TryGetValue( name, out var value ) ? value : null;


	/// <summary>
	/// A mode by name (case-insensitive), or null. The error shader draws every mode with its one, as native's material
	/// system gives it every mode (<c>CMaterial2</c>'s <c>bIsErrorShader</c>): a material that isn't there draws in any layer.
	/// </summary>
	public ShaderMode Mode( string name )
	{
		foreach ( var mode in Modes )
		{
			if ( string.Equals( mode.Name, name, StringComparison.OrdinalIgnoreCase ) ) return mode;
		}

		return IsErrorShader && Modes.Count > 0 ? Modes[0] : null;
	}

	/// <summary>Whether this is <c>shaders/error.shader</c>, by the name it was loaded from.</summary>
	public bool IsErrorShader => isErrorShader ??= IsErrorShaderName( Name );

	bool? isErrorShader;

	internal static bool IsErrorShaderName( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return false;
		var file = name.Replace( '\\', '/' );
		file = file[(file.LastIndexOf( '/' ) + 1)..];
		return file.Equals( "error.shader", StringComparison.OrdinalIgnoreCase ) || file.Equals( "error.shader_c", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>The index of a feature (<c>F_*</c>), or -1.</summary>
	public int FeatureIndex( string name )
	{
		var features = Features?.StaticCombos ?? [];
		for ( int i = 0; i < features.Length; i++ )
		{
			if ( string.Equals( features[i].Name, name, StringComparison.OrdinalIgnoreCase ) ) return i;
		}

		return -1;
	}

	/// <summary>
	/// Whether a feature (by <see cref="FeatureIndex"/>) selects code: a program's static combo follows it. A feature the
	/// shader only declares changes nothing it draws, as <c>sbox/common_features.slangh</c>'s <c>F_ADDITIVE_BLEND</c> in
	/// blendable.shader, which no combo reads: a material's value for it is ignored, as native ignores it.
	/// </summary>
	public bool FeatureSelectsCode( int index )
	{
		if ( index < 0 ) return false;
		for ( int p = 0; p < Programs.Length; p++ )
		{
			if ( p == (int)ShaderProgramType.Features || Programs[p]?.StaticCombos is not { } combos ) continue;
			foreach ( var combo in combos )
			{
				if ( combo.FeatureIndex == index ) return true;
			}
		}

		return false;
	}

	/// <summary>
	/// The static combo id of <paramref name="program"/> for a mode and the material's feature values, as
	/// <c>CMaterialLayer::ComputeStaticComboValuesForPerLayerProgramData</c> computes it: mode-set combos from the mode,
	/// feature combos from <paramref name="features"/> (by feature index; missing ones are 0), system combos from
	/// <paramref name="system"/> (by name; <c>S_SHADER_QUALITY</c> and <c>S_SUPPORTS_CLIP_DISTANCE</c> default to 1).
	/// Values are clamped to each combo's range.
	/// </summary>
	public ulong StaticComboId( ShaderProgram program, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> system = null )
	{
		ulong id = 0;
		foreach ( var combo in program.StaticCombos )
		{
			int value;
			if ( combo.Source == 0 && combo.FeatureIndex < 0 )
			{
				value = 0;
				foreach ( var (name, setting) in mode?.Settings ?? [] )
				{
					if ( string.Equals( name, combo.Name, StringComparison.OrdinalIgnoreCase ) ) value = setting;
				}
			}
			else if ( combo.Source == 0 )
			{
				value = combo.FeatureIndex < features.Length ? features[combo.FeatureIndex] : 0;
			}
			else
			{
				value = system?.Invoke( combo.Name ) ?? SystemDefault( combo.Name );
			}

			value = Math.Clamp( value, combo.Min, combo.Max );
			id += (ulong)(value - combo.Min) * combo.Stride;
		}

		return id;
	}

	static int SystemDefault( string combo ) => combo switch
	{
		"S_SHADER_QUALITY" => 1,
		"S_SUPPORTS_CLIP_DISTANCE" => 1,
		_ => 0,
	};

	/// <summary>
	/// The dynamic combo id of <paramref name="program"/>: each <c>D_*</c> combo's value from <paramref name="values"/>
	/// (render attributes, by name), or the feature it follows when it has one, else 0.
	/// </summary>
	public static ulong DynamicComboId( ShaderProgram program, Func<string, int?> values, ReadOnlySpan<int> features = default )
	{
		ulong id = 0;
		foreach ( var combo in program.DynamicCombos )
		{
			var value = values?.Invoke( combo.Name ) ?? (combo.FeatureIndex >= 0 && combo.FeatureIndex < features.Length ? features[combo.FeatureIndex] : 0);
			value = Math.Clamp( value, combo.Min, combo.Max );
			id += (ulong)(value - combo.Min) * combo.Stride;
		}

		return id;
	}

	/// <inheritdoc/>
	public override string ToString() => Name;
}
