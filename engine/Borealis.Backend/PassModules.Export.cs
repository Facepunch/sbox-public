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
	/// Writes the executable drawing tables into an offline shader. All source interpretation, combo rules,
	/// sampler annotations and render-state expressions are resolved here, while the compiler is available.
	/// </summary>
	internal static async Task ExportPrecompiled( SlangCompiler compiler, string source, string output, string shaderFolder )
	{
		var module = PassModule.FromText( Path.GetFullPath( source ), ShaderFormat.ModuleText( source, File.ReadAllText( source ) ), [shaderFolder] );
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
			var lookup = combos.Where( c => c.Name != PassModule.GpuDrivenCombo )
				.Select( c => new RuntimeLookupCombo { Name = c.Name, Min = c.Min, Max = c.Max, Static = c.Static, Feature = c.Feature } ).ToList();
			// Features can control sampler and blend state without being a stage's compile-time combo.
			lookup.AddRange( module.Features.Where( f => !lookup.Any( c => c.Name == f.Name ) )
				.Select( f => new RuntimeLookupCombo { Name = f.Name, Min = f.Min, Max = f.Max, Static = true, Feature = f.Name } ) );
			foreach ( var setting in shader.Modes.SelectMany( m => m.Settings ?? [] ).GroupBy( s => s.Combo ) )
				if ( !lookup.Any( c => c.Name == setting.Key ) ) lookup.Add( new RuntimeLookupCombo { Name = setting.Key, Min = Math.Min( 0, setting.Min( s => s.Value ) ), Max = Math.Max( 0, setting.Max( s => s.Value ) ), Static = true } );
			if ( kind == StageKind.Vertex ) lookup.Add( new RuntimeLookupCombo { Name = NoVertexWaves, Min = 0, Max = 1, Static = true } );
			var dynamics = combos.Where( c => !c.Static && c.Name != PassModule.GpuDrivenCombo ).ToArray();
			var variants = new List<RuntimeVariant>();
			var seen = new HashSet<string>( StringComparer.Ordinal );
			var compiledStages = new Dictionary<string, CompiledPassStage>( StringComparer.Ordinal );
			foreach ( var mode in shader.Modes )
			foreach ( var features in ExportCombinations( module.Features ) )
			foreach ( var dynamicValues in ExportCombinations( dynamics ) )
			for ( var noWaves = 0; noWaves <= (kind == StageKind.Vertex ? 1 : 0); noWaves++ )
			{
				var settings = Settings( mode );
				int? Dynamic( string name ) => name == PassModule.GpuDrivenCombo ? 0 : dynamicValues.TryGetValue( name, out var value ) ? value : null;
				var asked = AskedValues( module, kind, settings, features, Dynamic );
				var inputs = lookup.Select( c => c.Name == NoVertexWaves ? noWaves
					: asked.TryGetValue( c.Name, out var value ) ? value : features.GetValueOrDefault( c.Feature ?? c.Name, c.Min ) ).ToArray();
				if ( !seen.Add( string.Join( ',', inputs ) ) ) continue;
				var values = StageValues( module, kind, settings, features, Dynamic );
				ModuleStage stage = null;
				RuntimeSpecialization[] specializations = [];
				if ( module.Has( kind, values ) )
				{
					if ( noWaves != 0 ) values[NoVertexWaves] = noWaves;
					var key = string.Join( ';', values.OrderBy( x => x.Key, StringComparer.Ordinal ).Select( x => $"{x.Key}={x.Value}" ) );
					if ( !compiledStages.TryGetValue( key, out var compiled ) )
						compiledStages[key] = compiled = await compiler.CompilePassAsync( module, kind, values ).ConfigureAwait( false );
					stage = Describe( shader, kind, compiled, key, false, values, out var samplers );
					if ( samplers.Length > 0 )
					{
						int? Value( string name ) => values.TryGetValue( name, out var combo ) ? combo : features.TryGetValue( name, out var feature ) ? feature : null;
						var resources = stage.Resources.ToArray();
						foreach ( var (index, annotations) in samplers ) resources[index] = resources[index] with { Sampler = BackendContext.SurfaceSampler( annotations, Value ) };
						stage = Copy( stage, resources: resources );
					}
					specializations = compiled.Stage.Specializations.Select( s => new RuntimeSpecialization( s.Attribute, (uint)s.Id, (int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) ).ToArray();
					if ( kind == StageKind.Vertex && module.Expansion( values ) is { } expansion )
						stage = Copy( stage, expansion: PrimitiveExpansion.Parse( expansion.From, expansion.Vertices, expansion.Topology ) );
				}
				if ( kind == StageKind.Pixel )
				{
					stage ??= new ModuleStage { Type = type, Name = $"{Path.GetFileName( source )} pixel (none)" };
					var all = new Dictionary<string, int>( values, StringComparer.Ordinal );
					foreach ( var (name, value) in features ) all[name] = value;
					stage = Copy( stage, renderStates: Literals( module.RenderStates( all ) ) );
				}
				variants.Add( new RuntimeVariant { Values = inputs, Stage = stage, Specializations = specializations } );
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
			Name = Path.GetFileName( output ), Modes = [.. shader.Modes], Features = shader.Features.StaticCombos,
			Programs = [.. programs], BindingNames = [.. module.BindingNames()], BoolAttributes = attributes
		};
		var bytes = PrecompiledShaderArchive.Write( File.ReadAllBytes( output ), runtime );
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
