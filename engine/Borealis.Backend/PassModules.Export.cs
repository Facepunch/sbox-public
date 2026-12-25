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
		var (renderFeatures, otherFeatures) = module.StateFeatures();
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
			var lookup = combos.Select( c => new RuntimeLookupCombo { Name = c.Name, Min = c.Min, Max = c.Max, Static = c.Static, Feature = c.Feature } ).ToList();
			// Keep every feature in the material schema, but don't multiply stages by material-only toggles.
			var stageFeatures = module.Features.Where( f => combos.Any( c => c.Static && c.Feature == f.Name )
				|| otherFeatures.Contains( f.Name ) || (kind == StageKind.Pixel && renderFeatures.Contains( f.Name )) ).ToArray();
			lookup.AddRange( stageFeatures.Where( f => !lookup.Any( c => c.Name == f.Name ) )
				.Select( f => new RuntimeLookupCombo { Name = f.Name, Min = f.Min, Max = f.Max, Static = true, Feature = f.Name } ) );
			foreach ( var setting in shader.Modes.SelectMany( m => m.Settings ?? [] ).GroupBy( s => s.Combo ) )
				if ( !lookup.Any( c => c.Name == setting.Key ) ) lookup.Add( new RuntimeLookupCombo { Name = setting.Key, Min = Math.Min( 0, setting.Min( s => s.Value ) ), Max = Math.Max( 0, setting.Max( s => s.Value ) ), Static = true } );
			if ( genericForm is not null ) lookup.Add( new RuntimeLookupCombo { Name = "BOREALIS_GENERIC", Min = 0, Max = 1, Static = true } );
			if ( kind == StageKind.Vertex ) lookup.Add( new RuntimeLookupCombo { Name = PassModule.NoVertexWaves, Min = 0, Max = 1, Static = true } );
			var dynamics = combos.Where( c => !c.Static && c.Name != PassModule.GpuDrivenCombo ).ToArray();
			var variants = new List<RuntimeVariant>();
			var seen = new HashSet<string>( StringComparer.Ordinal );
			var compiledStages = new Dictionary<(int Generic, string Values), (ModuleStage Stage, (int Resource, Annotations Annotations)[] Samplers, RuntimeSpecialization[] Specializations)>();
			foreach ( var mode in shader.Modes )
				foreach ( var features in ExportCombinations( stageFeatures ) )
					foreach ( var dynamicValues in ExportCombinations( dynamics ) )
						for ( var generic = 0; generic <= (genericForm is not null ? 1 : 0); generic++ )
							for ( var gpuDriven = 0; gpuDriven <= (module.HasGpuDriven( kind ) ? 1 : 0); gpuDriven++ )
								for ( var noWaves = 0; noWaves <= (kind == StageKind.Vertex ? 1 : 0); noWaves++ )
								{
									// Generic stand-ins are CPU-driven; the GPU path always selects its specific cooked form.
									if ( generic != 0 && gpuDriven != 0 ) continue;
									var settings = Settings( mode );
									int? Dynamic( string name ) => name == PassModule.GpuDrivenCombo ? gpuDriven : dynamicValues.TryGetValue( name, out var value ) ? value : null;
									var asked = AskedValues( module, kind, settings, features, Dynamic );
									var inputs = lookup.Select( c => c.Name == "BOREALIS_GENERIC" ? generic : c.Name == PassModule.NoVertexWaves ? noWaves
										: asked.TryGetValue( c.Name, out var value ) ? value : features.GetValueOrDefault( c.Feature ?? c.Name, c.Min ) ).ToArray();
									if ( !seen.Add( string.Join( ',', inputs ) ) ) continue;
									var values = StageValues( module, kind, settings, features, Dynamic );
									ModuleStage stage = null;
									RuntimeSpecialization[] specializations = [];
									var unavailable = gpuDriven != 0 && (!module.GpuDrivenAllows( kind, asked ) || !module.Allows( kind, values ));
									if ( !unavailable && module.Has( kind, values ) )
									{
										if ( noWaves != 0 ) values[PassModule.NoVertexWaves] = noWaves;
										var compileValues = values;
										var stageModule = module;
										if ( generic != 0 && genericForm is { } form )
										{
											stageModule = form.Module;
											compileValues = new Dictionary<string, int>( values, StringComparer.Ordinal );
											foreach ( var combo in form.Runtime ) compileValues.Remove( combo );
										}
										var key = (generic, Values: module.KeyOf( compileValues ));
										if ( !compiledStages.TryGetValue( key, out var entry ) )
										{
											CompiledPassStage compiled;
											try { compiled = await stageFor( stageModule, kind, compileValues ).ConfigureAwait( false ); }
											catch ( ShaderCompileException ) when ( generic != 0 || (gpuDriven != 0 && module.GeneratesGpuDriven) )
											{
												// Optional forms can fail without losing the specific CPU shader: wait for its pipeline instead.
												compiled = null;
											}
											if ( compiled is not null )
											{
												var described = Describe( shader, kind, compiled, key.Values, gpuDriven != 0, compileValues, out entry.Samplers );
												// Pipeline identity comes from the cooked stage table, so equivalent stages share diagnostic names too.
												entry.Stage = Copy( described, name: $"{Path.GetFileName( output )} {compiled.Stage.Entry}" );
												entry.Specializations = compiled.Stage.Specializations.Select( s => new RuntimeSpecialization( s.Attribute, (uint)s.Id, (int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) ).ToArray();
											}
											compiledStages[key] = entry;
										}
										if ( entry.Stage is null )
										{
											// Older archives omit some combinations. A lookup for one reports the exact
											// missing variant, while the rest of the shader remains usable.
											if ( generic == 0 && gpuDriven == 0 ) continue;
											variants.Add( new RuntimeVariant { Values = inputs, Unavailable = true } );
											continue;
										}
										stage = entry.Stage;
										specializations = entry.Specializations;
										if ( entry.Samplers.Length > 0 )
										{
											int? Value( string name ) => compileValues.TryGetValue( name, out var combo ) ? combo : features.TryGetValue( name, out var feature ) ? feature : null;
											var resources = stage.Resources.ToArray();
											foreach ( var (index, annotations) in entry.Samplers ) resources[index] = resources[index] with { Sampler = BackendContext.SurfaceSampler( annotations, Value ) };
											stage = Copy( stage, resources: resources );
										}
										if ( kind == StageKind.Vertex && module.Expansion( values ) is { } expansion )
											stage = Copy( stage, expansion: PrimitiveExpansion.Parse( expansion.From, expansion.Vertices, expansion.Topology ) );
									}
									if ( !unavailable && kind == StageKind.Pixel )
									{
										stage ??= new ModuleStage { Type = type, Name = $"{Path.GetFileName( source )} pixel (none)" };
										var all = new Dictionary<string, int>( values, StringComparer.Ordinal );
										foreach ( var (name, value) in features ) all[name] = value;
										stage = Copy( stage, renderStates: Literals( module.RenderStates( all ) ) );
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
