using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using Borealis.Shaders;
using Borealis.Vulkan;

namespace Borealis.Backend;

public sealed partial class PassModules
{
	/// <summary>
	/// Writes executable pass-module tables into a compiled shader. All source interpretation, combo rules,
	/// sampler annotations and render-state expressions are resolved here, while the compiler is available.
	/// </summary>
	internal static async Task ExportPrecompiled( string source, string output, ShaderSourceBundle sources, PassModule module,
		Func<PassModule, StageKind, IReadOnlyDictionary<string, int>, Task<CompiledPassStage>> stageFor )
	{
		var shader = DescribeModule( module, output );
		var programs = new List<RuntimeProgram>();
		foreach ( var kind in Kinds )
		{
			if ( !module.MayHave( kind ) ) continue;
			var type = kind switch
			{
				StageKind.Vertex => ShaderProgramType.Vertex,
				StageKind.Pixel => ShaderProgramType.Pixel,
				StageKind.Compute => ShaderProgramType.Compute,
				StageKind.Task => ShaderProgramType.Task,
				StageKind.Mesh => ShaderProgramType.Mesh,
				_ => throw new InvalidOperationException()
			};
			var combos = module.Combos( kind );
			var genericForm = module.Generic( kind );
			var dynamics = combos.Where( c => !c.Static && c.Name != PassModule.GpuDrivenCombo ).ToArray();
			var modeSettings = shader.Modes.Select( Settings ).ToArray();

			// Phase 1: compile and describe each distinct stage over only the features its compile-time combos read.
			var comboFeatureNames = combos.Where( c => c.Feature is not null ).Select( c => c.Feature ).ToHashSet( StringComparer.Ordinal );
			var comboFeatures = module.Features.Where( f => comboFeatureNames.Contains( f.Name ) ).ToArray();
			var describedStages = new Dictionary<string, DescribedExportStage>( StringComparer.Ordinal );
			var extraFeatureNames = new HashSet<string>( StringComparer.Ordinal );
			var outputFileName = Path.GetFileName( output );

			var hasGeneric = genericForm is not null;
			var hasGpuDriven = module.HasGpuDriven( kind );
			var hasNoWaves = kind == StageKind.Vertex;

			foreach ( var (settings, features, dynamicValues, generic, gpuDriven, noWaves) in ExportStageVariants( modeSettings, comboFeatures, dynamics, hasGeneric, hasGpuDriven, hasNoWaves ) )
			{
				int? Dynamic( string name ) => name == PassModule.GpuDrivenCombo ? gpuDriven : dynamicValues.TryGetValue( name, out var value ) ? value : null;
				var asked = AskedValues( module, kind, settings, features, Dynamic );
				var values = StageValues( module, kind, settings, features, Dynamic );
				if ( gpuDriven != 0 && (!module.GpuDrivenAllows( kind, asked ) || !module.Allows( kind, values )) ) continue;
				if ( !module.Has( kind, values ) ) continue;
				if ( noWaves != 0 ) values[NoVertexWaves] = noWaves;
				var compileValues = values;
				var stageModule = module;
				if ( generic != 0 && genericForm is { } form )
				{
					stageModule = form.Module;
					compileValues = new Dictionary<string, int>( values, StringComparer.Ordinal );
					foreach ( var combo in form.Runtime ) compileValues.Remove( combo );
				}
				var key = StageExportKey( generic, compileValues );
				if ( describedStages.ContainsKey( key ) ) continue;

				CompiledPassStage compiled;
				try { compiled = await stageFor( stageModule, kind, compileValues ).ConfigureAwait( false ); }
				catch ( ShaderCompileException ) when ( generic != 0 || (gpuDriven != 0 && module.GeneratesGpuDriven) )
				{
					// Optional forms can fail without losing the specific CPU shader: wait for its pipeline instead.
					compiled = null;
				}

				if ( compiled is null )
				{
					describedStages[key] = null;
					continue;
				}

				// Pipeline identity comes from the cooked stage table, so equivalent stages share diagnostic names too.
				var baseStage = Copy( Describe( shader, kind, compiled, key, gpuDriven != 0, compileValues, out var samplers ), name: $"{outputFileName} {compiled.Stage.Entry}" );
				var specs = compiled.Stage.Specializations.Select( s => new RuntimeSpecialization( s.Attribute, (uint)s.Id, (int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) ).ToArray();
				var samplerNames = new HashSet<string>( StringComparer.Ordinal );
				foreach ( var (_, annotations) in samplers )
				{
					AnnotationExpression.AddNames( annotations.Filter, samplerNames );
					AnnotationExpression.AddNames( annotations.AddressU, samplerNames );
					AnnotationExpression.AddNames( annotations.AddressV, samplerNames );
					AnnotationExpression.AddNames( annotations.AddressW, samplerNames );
				}
				extraFeatureNames.UnionWith( samplerNames );
				describedStages[key] = new DescribedExportStage( baseStage, samplers, [.. samplerNames.Order( StringComparer.Ordinal )], specs );
			}

			// Phase 2: include only features that actually affect this stage's combos, conditional samplers, or pixel render states.
			HashSet<string> renderStateDeps = null;
			if ( kind == StageKind.Pixel )
			{
				renderStateDeps = module.RenderStateDependencies();
				foreach ( var f in module.Features )
					if ( renderStateDeps.Contains( f.Name ) ) extraFeatureNames.Add( f.Name );
			}

			var lookup = combos.Select( c => new RuntimeLookupCombo { Name = c.Name, Min = c.Min, Max = c.Max, Static = c.Static, Feature = c.Feature } ).ToList();
			// Features can control sampler and blend state without being a stage's compile-time combo.
			lookup.AddRange( module.Features.Where( f => extraFeatureNames.Contains( f.Name ) && !lookup.Any( c => c.Name == f.Name ) )
				.Select( f => new RuntimeLookupCombo { Name = f.Name, Min = f.Min, Max = f.Max, Static = true, Feature = f.Name } ) );
			foreach ( var setting in shader.Modes.SelectMany( m => m.Settings ?? [] ).GroupBy( s => s.Combo ) )
				if ( !lookup.Any( c => c.Name == setting.Key ) ) lookup.Add( new RuntimeLookupCombo { Name = setting.Key, Min = Math.Min( 0, setting.Min( s => s.Value ) ), Max = Math.Max( 0, setting.Max( s => s.Value ) ), Static = true } );
			if ( genericForm is not null ) lookup.Add( new RuntimeLookupCombo { Name = "BOREALIS_GENERIC", Min = 0, Max = 1, Static = true } );
			if ( kind == StageKind.Vertex ) lookup.Add( new RuntimeLookupCombo { Name = NoVertexWaves, Min = 0, Max = 1, Static = true } );

			var stageFeatures = module.Features.Where( f => comboFeatureNames.Contains( f.Name ) || extraFeatureNames.Contains( f.Name ) ).ToArray();
			string[] orderedRenderStateDeps = null;
			if ( renderStateDeps is not null )
			{
				var knownNames = stageFeatures.Select( f => f.Name )
					.Concat( lookup.Select( c => c.Name ) )
					.ToHashSet( StringComparer.Ordinal );
				orderedRenderStateDeps = [.. renderStateDeps.Where( knownNames.Contains ).Order( StringComparer.Ordinal )];
			}
			var variants = new List<RuntimeVariant>();
			var seen = new HashSet<int[]>( ArrayKeyComparer<int>.Instance );
			var samplerStageCache = new Dictionary<(ModuleStage Base, string SamplerValues), ModuleStage>();
			var expansionStageCache = new Dictionary<(ModuleStage Base, PrimitiveExpansion Expansion), ModuleStage>();
			var renderStatesCache = new Dictionary<string, IReadOnlyList<(int State, ShaderVariable Variable)>>( StringComparer.Ordinal );
			var pixelStageCache = new Dictionary<(ModuleStage Base, IReadOnlyList<(int State, ShaderVariable Variable)> States), ModuleStage>();
			var pixelNoneStage = kind == StageKind.Pixel ? new ModuleStage { Type = type, Name = $"{Path.GetFileName( source )} pixel (none)" } : null;

			foreach ( var (settings, features, dynamicValues, generic, gpuDriven, noWaves) in ExportStageVariants( modeSettings, stageFeatures, dynamics, hasGeneric, hasGpuDriven, hasNoWaves ) )
			{
				int? Dynamic( string name ) => name == PassModule.GpuDrivenCombo ? gpuDriven : dynamicValues.TryGetValue( name, out var value ) ? value : null;
				var asked = AskedValues( module, kind, settings, features, Dynamic );
				var inputs = new int[lookup.Count];
				for ( var i = 0; i < lookup.Count; i++ )
				{
					var c = lookup[i];
					inputs[i] = c.Name == "BOREALIS_GENERIC" ? generic
						: c.Name == NoVertexWaves ? noWaves
						: asked.TryGetValue( c.Name, out var value ) ? value
						: features.GetValueOrDefault( c.Feature ?? c.Name, c.Min );
				}
				if ( !seen.Add( inputs ) ) continue;

				var values = StageValues( module, kind, settings, features, Dynamic );
				ModuleStage stage = null;
				RuntimeSpecialization[] specializations = [];
				var unavailable = gpuDriven != 0 && (!module.GpuDrivenAllows( kind, asked ) || !module.Allows( kind, values ));
				if ( !unavailable && module.Has( kind, values ) )
				{
					if ( noWaves != 0 ) values[NoVertexWaves] = noWaves;
					var compileValues = values;
					if ( generic != 0 && genericForm is { } form )
					{
						compileValues = new Dictionary<string, int>( values, StringComparer.Ordinal );
						foreach ( var combo in form.Runtime ) compileValues.Remove( combo );
					}
					var key = StageExportKey( generic, compileValues );
					var described = describedStages[key];
					if ( described is null )
					{
						// Older archives omit some combinations. A lookup for one reports the exact
						// missing variant, while the rest of the shader remains usable.
						if ( generic == 0 && gpuDriven == 0 ) continue;
						variants.Add( new RuntimeVariant { Values = inputs, Unavailable = true } );
						continue;
					}

					stage = described.Stage;
					if ( described.Samplers.Length > 0 )
					{
						int? Value( string name ) => compileValues.TryGetValue( name, out var combo ) ? combo : features.TryGetValue( name, out var feature ) ? feature : null;
						var samplerKey = ValuesKey( described.SamplerNames, Value );
						if ( !samplerStageCache.TryGetValue( (stage, samplerKey), out var withSamplers ) )
						{
							var resources = stage.Resources.ToArray();
							foreach ( var (index, annotations) in described.Samplers ) resources[index] = resources[index] with { Sampler = BackendContext.SurfaceSampler( annotations, Value ) };
							samplerStageCache[(stage, samplerKey)] = withSamplers = Copy( stage, resources: resources );
						}
						stage = withSamplers;
					}
					specializations = described.Specializations;
					if ( kind == StageKind.Vertex && module.Expansion( values ) is { } expansion )
					{
						var parsed = PrimitiveExpansion.Parse( expansion.From, expansion.Vertices, expansion.Topology );
						if ( !expansionStageCache.TryGetValue( (stage, parsed), out var withExpansion ) )
							expansionStageCache[(stage, parsed)] = withExpansion = Copy( stage, expansion: parsed );
						stage = withExpansion;
					}
				}
				if ( !unavailable && kind == StageKind.Pixel )
				{
					stage ??= pixelNoneStage;
					int? RenderStateValue( string name ) => features.TryGetValue( name, out var feature ) ? feature : values.TryGetValue( name, out var combo ) ? combo : null;
					var statesKey = ValuesKey( orderedRenderStateDeps, RenderStateValue );
					if ( !renderStatesCache.TryGetValue( statesKey, out var renderStates ) )
					{
						var all = new Dictionary<string, int>( values, StringComparer.Ordinal );
						foreach ( var (name, value) in features ) all[name] = value;
						renderStatesCache[statesKey] = renderStates = Literals( module.RenderStates( all ) );
					}
					if ( !pixelStageCache.TryGetValue( (stage, renderStates), out var withStates ) )
						pixelStageCache[(stage, renderStates)] = withStates = Copy( stage, renderStates: renderStates );
					stage = withStates;
				}
				variants.Add( new RuntimeVariant { Values = inputs, Stage = stage, Specializations = specializations, Unavailable = unavailable } );
			}
			programs.Add( new RuntimeProgram
			{
				Type = type,
				StaticCombos = (int)type < shader.Programs.Length ? shader[type]?.StaticCombos ?? [] : [],
				DynamicCombos = (int)type < shader.Programs.Length ? shader[type]?.DynamicCombos ?? [] : [],
				LookupCombos = [.. lookup],
				Variants = [.. variants]
			} );
		}
		var attributes = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, new Dictionary<string, int>() ) )
			if ( kind == "Bool" && value is [var first, ..] ) attributes.TryAdd( name, first != 0 );
		var runtime = new RuntimeShader
		{
			Name = Path.GetFileName( output ),
			Modes = [.. shader.Modes],
			Features = shader.Features.StaticCombos,
			Programs = [.. programs],
			BindingNames = [.. module.BindingNames()],
			BoolAttributes = attributes,
			UsesStandardSurface = module.UsesStandardSurface,
			GpuDrivenReadsDrawIds = module.GeneratesGpuDriven && EmbeddedGpuDriven.ReadsDrawIds( module.Text )
		};
		var bytes = PrecompiledShaderArchive.Write( runtime, sources );
		var temporary = output + "." + Guid.NewGuid().ToString( "N" ) + ".tmp";
		try
		{
			File.WriteAllBytes( temporary, bytes );
			File.Move( temporary, output, overwrite: true );
		}
		finally
		{
			if ( File.Exists( temporary ) ) File.Delete( temporary );
		}
	}

	sealed record DescribedExportStage( ModuleStage Stage, (int Resource, Annotations Annotations)[] Samplers, string[] SamplerNames, RuntimeSpecialization[] Specializations );

	static string StageExportKey( int generic, Dictionary<string, int> compileValues ) =>
		$"{generic}|" + string.Join( ';', compileValues.OrderBy( x => x.Key, StringComparer.Ordinal ).Select( x => $"{x.Key}={x.Value}" ) );

	static string ValuesKey( string[] names, Func<string, int?> lookup )
	{
		if ( names.Length == 0 ) return "";
		var parts = new string[names.Length];
		for ( var i = 0; i < names.Length; i++ )
		{
			var v = lookup( names[i] );
			parts[i] = v.HasValue ? v.Value.ToString( System.Globalization.CultureInfo.InvariantCulture ) : "";
		}
		return string.Join( ',', parts );
	}

	static IEnumerable<(Dictionary<string, int> Settings, Dictionary<string, int> Features, Dictionary<string, int> DynamicValues, int Generic, int GpuDriven, int NoWaves)> ExportStageVariants(
		Dictionary<string, int>[] modeSettings,
		IReadOnlyList<PassCombo> featuresList,
		IReadOnlyList<PassCombo> dynamics,
		bool hasGeneric,
		bool hasGpuDriven,
		bool hasNoWaves )
	{
		for ( var modeIndex = 0; modeIndex < modeSettings.Length; modeIndex++ )
		{
			var settings = modeSettings[modeIndex];
			foreach ( var features in ExportCombinations( featuresList ) )
				foreach ( var dynamicValues in ExportCombinations( dynamics ) )
					for ( var generic = 0; generic <= (hasGeneric ? 1 : 0); generic++ )
						for ( var gpuDriven = 0; gpuDriven <= (hasGpuDriven ? 1 : 0); gpuDriven++ )
							for ( var noWaves = 0; noWaves <= (hasNoWaves ? 1 : 0); noWaves++ )
							{
								// Generic stand-ins are CPU-driven; the GPU path always selects its specific cooked form.
								if ( generic != 0 && gpuDriven != 0 ) continue;
								yield return (settings, features, dynamicValues, generic, gpuDriven, noWaves);
							}
		}
	}

	static IEnumerable<Dictionary<string, int>> ExportCombinations( IReadOnlyList<PassCombo> combos )
	{
		var values = combos.Select( c => c.Min ).ToArray();
		while ( true )
		{
			var result = new Dictionary<string, int>( StringComparer.Ordinal );
			for ( var i = 0; i < combos.Count; i++ ) result[combos[i].Name] = values[i];
			yield return result;
			var at = values.Length - 1;
			while ( at >= 0 && values[at] == combos[at].Max ) { values[at] = combos[at].Min; at--; }
			if ( at < 0 ) yield break;
			values[at]++;
		}
	}
}
