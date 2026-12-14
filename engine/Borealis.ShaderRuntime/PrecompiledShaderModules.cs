using Borealis.Shaders;
using Borealis.Vulkan;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Borealis.ShaderRuntime;

/// <summary>
/// Loads only the runtime projection in compiled shader archives. Missing variants are content errors: this provider
/// has no source lookup, shader compiler, cache directory, background jobs, or native compiler library dependency.
/// </summary>
public sealed class PrecompiledShaderModules : IShaderModules
{
	readonly bool vertexWaveOps;
	readonly object gate = new();
	readonly Dictionary<string, (long Length, DateTime Modified, ShaderFile Shader)> files = new( StringComparer.OrdinalIgnoreCase );
	readonly ConditionalWeakTable<ShaderFile, LoadedShader> loaded = new();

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
			var bytes = File.ReadAllBytes( path );
			var archive = PrecompiledShaderArchive.Read( bytes, path );
			var shader = ShaderFile.FromModule( path, archive.Modes, archive.Features,
				archive.Programs.Where( p => p.Type is not (ShaderProgramType.Task or ShaderProgramType.Mesh) ).Select( p => (p.Type, p.StaticCombos, p.DynamicCombos) ), () => archive.BoolAttributes );
			loaded.Add( shader, new LoadedShader( archive, Convert.ToHexString( SHA256.HashData( bytes ) ) ) );
			files[path] = (info.Length, info.LastWriteTimeUtc, shader);
			return shader;
		}
	}

	/// <inheritdoc/>
	public ShaderFile DescribeStandalone( string compiledPath ) => PrecompiledShaderArchive.HasProjection( compiledPath ) ? Describe( compiledPath ) : null;

	/// <inheritdoc/>
	public IReadOnlyCollection<string> BindingNames( ShaderFile shader ) => loaded.TryGetValue( shader, out var archive ) ? archive.Shader.BindingNames : [];

	/// <inheritdoc/>
	public ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes )
	{
		if ( !loaded.TryGetValue( shader, out var archive ) ) return null;
		// A single lookup input vector is temporary; the archive and its executable stage objects are shared by draws.
		var values = features.ToArray();
		var settings = Settings( mode );
		var key = archive.Identity;
		ModuleStage Stage( ShaderProgramType type )
		{
			if ( !archive.Programs.TryGetValue( type, out var program ) ) return null;
			var (variant, index) = Select( shader, program, settings, values, dynamicCombos );
			key += $"|{(int)type}:{index}";
			var stage = Specialize( variant, attributes );
			if ( stage is not null ) foreach ( var constant in stage.Constants ) key += $",{constant.Id}={constant.Value}";
			return stage;
		}
		var vertex = Stage( ShaderProgramType.Vertex );
		var pixel = Stage( ShaderProgramType.Pixel );
		var compute = Stage( ShaderProgramType.Compute );
		var task = Stage( ShaderProgramType.Task );
		var mesh = Stage( ShaderProgramType.Mesh );
		return new ModuleProgram { Vertex = vertex, Pixel = pixel, Compute = compute, Task = task, Mesh = mesh, Key = key };
	}

	/// <inheritdoc/>
	public IReadOnlyList<(int State, ShaderVariable Variable)> PixelRenderStates( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features )
	{
		if ( !loaded.TryGetValue( shader, out var archive ) || !archive.Programs.TryGetValue( ShaderProgramType.Pixel, out var program ) ) return null;
		return Select( shader, program, Settings( mode ), features, null ).Variant.Stage?.RenderStates;
	}

	(RuntimeVariant Variant, int Index) Select( ShaderFile shader, ProgramTable program, Dictionary<string, int> settings, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos )
	{
		var values = new int[program.Program.LookupCombos.Length];
		for ( int i = 0; i < values.Length; i++ )
		{
			var combo = program.Program.LookupCombos[i];
			int value;
			if ( combo.Name == "BOREALIS_NO_VERTEX_WAVES" ) value = vertexWaveOps ? 0 : 1;
			else if ( combo.Name == "BOREALIS_GPU_DRIVEN" ) value = 0;
			else if ( settings.TryGetValue( combo.Name, out var setting ) ) value = setting;
			else if ( combo.Static )
			{
				var index = combo.Feature is null ? -1 : shader.FeatureIndex( combo.Feature );
				value = index >= 0 && index < features.Length ? features[index] : combo.Min;
			}
			else value = dynamicCombos?.Invoke( combo.Name ) ?? combo.Min;
			values[i] = Math.Clamp( value, combo.Min, combo.Max );
		}
		var key = string.Join( ',', values );
		if ( !program.Indices.TryGetValue( key, out var variantIndex ) )
		{
			var requested = string.Join( ", ", program.Program.LookupCombos.Select( (combo, i) => $"{combo.Name}={values[i]}" ) );
			throw new InvalidDataException( $"Precompiled shader '{shader.Name}' has no {program.Program.Type} variant for [{requested}]. Rebuild the shader archive with the required feature and device variants." );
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
			Type = stage.Type, Name = stage.Name, Spirv = stage.Spirv, AttributeMap = stage.AttributeMap,
			ThreadGroupSize = stage.ThreadGroupSize, Constants = constants.ToArray(), GenericConstants = stage.GenericConstants,
			Resources = stage.Resources, Globals = stage.Globals, GlobalMembers = stage.GlobalMembers, ConstantBuffers = stage.ConstantBuffers,
			RenderStates = stage.RenderStates, Expansion = stage.Expansion, GpuDriven = stage.GpuDriven, RecordTextures = stage.RecordTextures
		};
	}

	sealed class LoadedShader
	{
		internal readonly RuntimeShader Shader;
		internal readonly string Identity;
		internal readonly Dictionary<ShaderProgramType, ProgramTable> Programs;
		internal LoadedShader( RuntimeShader shader, string identity )
		{
			Shader = shader;
			Identity = identity;
			Programs = shader.Programs.ToDictionary( p => p.Type, p => new ProgramTable( p ) );
		}
	}

	sealed class ProgramTable
	{
		internal readonly RuntimeProgram Program;
		internal readonly Dictionary<string, int> Indices;
		internal readonly int[] StageIndices;
		internal ProgramTable( RuntimeProgram program )
		{
			Program = program;
			Indices = program.Variants.Select( (v, i) => (Key: string.Join( ',', v.Values ), Index: i) ).ToDictionary( v => v.Key, v => v.Index, StringComparer.Ordinal );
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
