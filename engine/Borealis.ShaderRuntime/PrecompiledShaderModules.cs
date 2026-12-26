using Borealis.Shaders;
using Borealis.Vulkan;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Borealis.ShaderRuntime;

/// <summary>
/// Loads executable stages and metadata directly from compiled shader archives. Missing variants are content errors: this provider
/// has no source lookup, shader compiler, cache directory, background jobs, or native compiler library dependency.
/// </summary>
public sealed class PrecompiledShaderModules : IShaderModules
{
	readonly bool vertexWaveOps;
	readonly object gate = new();
	readonly Dictionary<string, (long Length, DateTime Modified, ShaderFile Shader)> files = new( StringComparer.OrdinalIgnoreCase );
	readonly ConditionalWeakTable<ShaderFile, LoadedShader> loaded = new();
	readonly ConditionalWeakTable<ShaderFile, Dictionary<string, ShaderFile>> aliases = new();

	/// <summary>Create an archive provider for the device's vertex-stage subgroup-operation support.</summary>
	public PrecompiledShaderModules( bool vertexWaveOps = true ) => this.vertexWaveOps = vertexWaveOps;

	/// <inheritdoc/>
	public bool Has( ShaderFile shader ) => shader is not null && loaded.TryGetValue( shader, out _ );

	/// <inheritdoc/>
	public ShaderFile Describe( string compiledPath )
	{
		var path = Path.GetFullPath( compiledPath );
		lock ( gate )
		{
			var info = new FileInfo( path );
			if ( files.TryGetValue( path, out var previous ) && previous.Length == info.Length && previous.Modified == info.LastWriteTimeUtc ) return previous.Shader;
			var archive = PrecompiledShaderArchive.Load( path, out var identity );
			if ( archive.Surface is not null )
			{
				PrecompiledSurfaceShaders.Store( path, info, archive.Surface );
				files[path] = (info.Length, info.LastWriteTimeUtc, null);
				return null;
			}
			var shader = ShaderFile.FromModule( path, archive.Modes, archive.Features,
				archive.Programs.Where( p => p.Type is not (ShaderProgramType.Task or ShaderProgramType.Mesh) ).Select( p => (p.Type, p.StaticCombos, p.DynamicCombos) ), () => archive.BoolAttributes );
			loaded.Add( shader, new LoadedShader( archive, identity ) );
			files[path] = (info.Length, info.LastWriteTimeUtc, shader);
			return shader;
		}
	}

	/// <inheritdoc/>
	public ShaderFile Describe( string name, byte[] compiled )
	{
		var archive = PrecompiledShaderArchive.Read( compiled, name );
		if ( archive.Surface is not null ) return null;
		var identity = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( compiled ) );
		var shader = ShaderFile.FromModule( name, archive.Modes, archive.Features,
			archive.Programs.Where( p => p.Type is not (ShaderProgramType.Task or ShaderProgramType.Mesh) ).Select( p => (p.Type, p.StaticCombos, p.DynamicCombos) ), () => archive.BoolAttributes );
		loaded.Add( shader, new LoadedShader( archive, identity ) );
		return shader;
	}

	/// <inheritdoc/>
	public void Invalidate( string compiledPath )
	{
		if ( string.IsNullOrEmpty( compiledPath ) ) return;
		var path = Path.GetFullPath( compiledPath );
		lock ( gate ) files.Remove( path );
	}

	/// <summary>Reads cached executable bytes while preserving the mounted resource's identity.</summary>
	internal ShaderFile Describe( string compiledPath, string resourceName )
	{
		var original = Describe( compiledPath );
		resourceName = Path.GetFullPath( resourceName );
		if ( original is null || string.Equals( original.Name, resourceName, StringComparison.OrdinalIgnoreCase ) ) return original;
		lock ( gate )
		{
			var names = aliases.GetValue( original, _ => new( StringComparer.OrdinalIgnoreCase ) );
			if ( names.TryGetValue( resourceName, out var known ) ) return known;
			var archive = loaded.GetValue( original, _ => throw new InvalidOperationException( "Cooked shader was not registered." ) );
			var shader = ShaderFile.FromModule( resourceName, archive.Shader.Modes, archive.Shader.Features,
				archive.Shader.Programs.Where( p => p.Type is not (ShaderProgramType.Task or ShaderProgramType.Mesh) ).Select( p => (p.Type, p.StaticCombos, p.DynamicCombos) ), () => archive.Shader.BoolAttributes );
			loaded.Add( shader, archive );
			names.Add( resourceName, shader );
			return shader;
		}
	}

	/// <inheritdoc/>
	public ShaderFile DescribeStandalone( string compiledPath ) => PrecompiledShaderArchive.IsCompiled( compiledPath ) ? Describe( compiledPath ) : null;

	/// <inheritdoc/>
	public IReadOnlyCollection<string> BindingNames( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) ? archive.Shader.BindingNames : [];

	/// <inheritdoc/>
	public bool HasGpuDriven( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) && archive.HasGpuDriven;

	/// <inheritdoc/>
	public bool GpuDrivenReadsDrawIds( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) && archive.Shader.GpuDrivenReadsDrawIds;

	/// <inheritdoc/>
	public bool CoveredByStandardSurface( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) && archive.Shader.UsesStandardSurface;

	/// <summary>Dynamic combos read by cooked generic stages' uniforms, rather than keyed by their SPIR-V.</summary>
	public IReadOnlyCollection<string> GenericRuntimeCombos( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) ? archive.GenericRuntimeCombos : [];

	/// <inheritdoc/>
	public ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: false );

	/// <inheritdoc/>
	public ModuleProgram CompileGpuDriven( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		HasGpuDriven( shader ) ? Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: true ) : null;

	/// <inheritdoc/>
	public ModuleProgram CompileGeneric( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool wait = false ) =>
		loaded.TryGetValue( shader, out var archive ) && archive.HasGeneric ? Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: false, generic: true ) : null;

	ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool gpuDriven, bool generic = false )
	{
		if ( !loaded.TryGetValue( shader, out var archive ) ) return null;
		// A single lookup input vector is temporary; the archive and its executable stage objects are shared by draws.
		var values = features.ToArray();
		var settings = Settings( mode );
		var key = archive.Identity;
		var unavailable = false;
		var anyGeneric = false;
		ModuleStage Stage( ShaderProgramType type )
		{
			if ( !archive.Programs.TryGetValue( type, out var program ) ) return null;
			var (variant, index) = Select( shader, program, settings, values, dynamicCombos, gpuDriven, generic );
			key += $"|{(int)type}:{index}";
			unavailable |= variant.Unavailable;
			var stage = Specialize( variant, attributes );
			anyGeneric |= program.HasGeneric && stage?.Spirv is not null;
			if ( stage is not null ) foreach ( var constant in stage.Constants ) key += $",{constant.Id}={constant.Value}";
			return stage;
		}
		var vertex = Stage( ShaderProgramType.Vertex );
		var pixel = Stage( ShaderProgramType.Pixel );
		var compute = Stage( ShaderProgramType.Compute );
		var task = Stage( ShaderProgramType.Task );
		var mesh = Stage( ShaderProgramType.Mesh );
		if ( generic && (unavailable || !anyGeneric) ) return null;
		if ( gpuDriven && (unavailable || compute?.Spirv is not null || mesh?.Spirv is not null || vertex is not { GpuDriven: true, Spirv: not null }) ) return null;
		return new ModuleProgram { Vertex = vertex, Pixel = pixel, Compute = compute, Task = task, Mesh = mesh, Key = key };
	}

	/// <inheritdoc/>
	public IReadOnlyList<(int State, ShaderVariable Variable)> PixelRenderStates( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features )
	{
		if ( !loaded.TryGetValue( shader, out var archive ) || !archive.Programs.TryGetValue( ShaderProgramType.Pixel, out var program ) ) return null;
		return Select( shader, program, Settings( mode ), features, null ).Variant.Stage?.RenderStates;
	}

	(RuntimeVariant Variant, int Index) Select( ShaderFile shader, ProgramTable program, Dictionary<string, int> settings, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, bool gpuDriven = false, bool generic = false )
	{
		var length = program.Program.LookupCombos.Length;
		Span<int> values = length <= 64 ? stackalloc int[length] : new int[length];
		for ( int i = 0; i < values.Length; i++ )
		{
			var combo = program.Program.LookupCombos[i];
			int value;
			if ( combo.Name == "BOREALIS_NO_VERTEX_WAVES" ) value = vertexWaveOps ? 0 : 1;
			else if ( combo.Name == "BOREALIS_GPU_DRIVEN" ) value = gpuDriven ? 1 : 0;
			else if ( combo.Name == "BOREALIS_GENERIC" ) value = generic ? 1 : 0;
			else if ( settings.TryGetValue( combo.Name, out var setting ) ) value = setting;
			else if ( combo.Static )
			{
				var index = combo.Feature is null ? -1 : shader.FeatureIndex( combo.Feature );
				value = index >= 0 ? index < features.Length ? features[index] : shader.Features.StaticCombos[index].Min : combo.Min;
			}
			else value = dynamicCombos?.Invoke( combo.Name ) ?? combo.Min;
			values[i] = Math.Clamp( value, combo.Min, combo.Max );
		}
		if ( !program.Indices.TryGetValue( values, out var variantIndex ) )
		{
			var requested = new string[length];
			for ( int i = 0; i < length; i++ ) requested[i] = $"{program.Program.LookupCombos[i].Name}={values[i]}";
			throw new InvalidDataException( $"Precompiled shader '{shader.Name}' has no {program.Program.Type} variant for [{string.Join( ", ", requested )}]. Rebuild the shader archive with the required feature and device variants." );
		}
		return (program.Program.Variants[variantIndex], program.StageIndices[variantIndex]);
	}

	static Dictionary<string, int> Settings( ShaderMode mode )
	{
		var settings = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var (name, value) in mode?.Settings ?? [] ) settings[name] = value;
		return settings;
	}

	static ModuleStage Specialize( RuntimeVariant variant, Func<string, int?> attributes )
	{
		var stage = variant.Stage;
		if ( stage is null || variant.Specializations.Length == 0 ) return stage;
		var constants = new List<SpecializationConstant>( stage.Constants );
		foreach ( var slot in variant.Specializations )
		{
			var value = unchecked((uint)(attributes?.Invoke( slot.Name ) ?? slot.Default));
			var index = constants.FindIndex( c => c.Id == slot.Id );
			var constant = new SpecializationConstant( slot.Id, value );
			if ( index < 0 ) constants.Add( constant ); else constants[index] = constant;
		}
		return new ModuleStage
		{
			Type = stage.Type,
			Name = stage.Name,
			Spirv = stage.Spirv,
			AttributeMap = stage.AttributeMap,
			ThreadGroupSize = stage.ThreadGroupSize,
			Constants = constants.ToArray(),
			GenericConstants = stage.GenericConstants,
			Resources = stage.Resources,
			Globals = stage.Globals,
			GlobalMembers = stage.GlobalMembers,
			ConstantBuffers = stage.ConstantBuffers,
			RenderStates = stage.RenderStates,
			Expansion = stage.Expansion,
			GpuDriven = stage.GpuDriven,
			RecordTextures = stage.RecordTextures
		};
	}

	sealed class LoadedShader
	{
		internal readonly RuntimeShader Shader;
		internal readonly string Identity;
		internal readonly bool HasGpuDriven;
		internal readonly bool HasGeneric;
		internal readonly HashSet<string> GenericRuntimeCombos;
		internal readonly Dictionary<ShaderProgramType, ProgramTable> Programs;
		internal LoadedShader( RuntimeShader shader, string identity )
		{
			Shader = shader;
			Identity = identity;
			HasGpuDriven = shader.Programs.Any( p => p.Type == ShaderProgramType.Vertex && p.Variants.Any( v => !v.Unavailable && v.Stage is { GpuDriven: true, Spirv: not null } ) );
			Programs = shader.Programs.ToDictionary( p => p.Type, p => new ProgramTable( p ) );
			HasGeneric = Programs.Values.Any( p => p.HasGeneric );
			GenericRuntimeCombos = Programs.Values.SelectMany( p => p.GenericRuntimeCombos ).ToHashSet( StringComparer.Ordinal );
		}
	}

	sealed class ProgramTable
	{
		internal readonly RuntimeProgram Program;
		internal readonly bool HasGeneric;
		internal readonly HashSet<string> GenericRuntimeCombos;
		/// <summary>Variant indices by lookup values, keyed by the variants' own value arrays.</summary>
		internal readonly Dictionary<int[], int>.AlternateLookup<ReadOnlySpan<int>> Indices;
		internal readonly int[] StageIndices;
		internal ProgramTable( RuntimeProgram program )
		{
			Program = program;
			var generic = Array.FindIndex( program.LookupCombos, c => c.Name == "BOREALIS_GENERIC" );
			HasGeneric = generic >= 0;
			GenericRuntimeCombos = program.Variants.Where( v => HasGeneric && v.Values[generic] != 0 && !v.Unavailable )
				.SelectMany( v => v.Stage?.GlobalMembers ?? [] ).Select( m => m.Variable )
				.Where( v => v?.Name?.StartsWith( ShaderAbi.RuntimeComboPrefix, StringComparison.Ordinal ) == true && !string.IsNullOrEmpty( v.Attribute ) )
				.Select( v => v.Attribute ).ToHashSet( StringComparer.Ordinal );
			var indices = new Dictionary<int[], int>( program.Variants.Length, ArrayKeyComparer<int>.Instance );
			for ( int i = 0; i < program.Variants.Length; i++ ) indices.Add( program.Variants[i].Values, i );
			Indices = indices.GetAlternateLookup<ReadOnlySpan<int>>();
			var stages = new Dictionary<ModuleStage, int>( ReferenceEqualityComparer.Instance );
			StageIndices = new int[program.Variants.Length];
			for ( int i = 0; i < program.Variants.Length; i++ )
			{
				var stage = program.Variants[i].Stage;
				if ( stage is null ) { StageIndices[i] = -1; continue; }
				if ( !stages.TryGetValue( stage, out var index ) ) stages.Add( stage, index = stages.Count );
				StageIndices[i] = index;
			}
		}
	}
}
