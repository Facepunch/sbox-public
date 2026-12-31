using Sandbox.AssetCompiler.Meshes;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>A mesh of a level of detail that was made by simplifying another.</summary>
/// <param name="Level">The level it's for.</param>
/// <param name="Source">The mesh it's made from.</param>
/// <param name="Error">How far its surface is from the full one's, as the sum of this level and those before it.</param>
sealed record AutoLod( int Level, int Source, ModelMesh Mesh, float Error );

/// <summary>Makes the levels of detail that a model's document leaves to be simplified automatically.</summary>
static class AutoLods
{
	/// <summary>What to make, before it's known whether anything is left of it.</summary>
	/// <param name="Before">The step it goes on from, or -1.</param>
	/// <param name="Reduction">How much is left of the full mesh, not of the level before.</param>
	readonly record struct Step( int Level, int Source, int Before, float Reduction );

	/// <summary>Whether an LODGroup's meshes are simplified, rather than drawn as they are.</summary>
	public static bool IsAutomatic( Kv3Value group ) => group.GetInt( "auto_simplify_mode" ) != 0;

	/// <summary>Whether they're the ones it lists, rather than those of the level before.</summary>
	static bool HasOwnMeshes( Kv3Value group ) => group.GetInt( "auto_simplify_mode" ) == 2;

	/// <summary>What a mesh is called that's made from another.</summary>
	public static string NameOf( string source, int level ) => $"{source}_autolod{level}";

	/// <summary>
	/// Makes the meshes of every automatic level. Those have no morph targets, and show in the same body groups as what
	/// they're made from.
	/// </summary>
	/// <param name="groups">Every LODGroup, the closest first. That one is never simplified.</param>
	/// <param name="meshes">Every mesh of the model, by what the groups call it.</param>
	/// <param name="report">Is told what's wrong with a level.</param>
	public static List<AutoLod> Create( IReadOnlyList<Kv3Value> groups, IReadOnlyList<(string Name, ModelMesh Mesh)> meshes, Action<int, CompileSeverity, string> report, CancellationToken token = default )
	{
		var options = new LodSimplification[groups.Count];
		for ( var i = 1; i < options.Length; i++ )
		{
			if ( IsAutomatic( groups[i] ) ) options[i] = LodSimplification.Read( groups[i], x => report( i, CompileSeverity.Warning, x ) );
		}

		var steps = Plan( groups, meshes, options );
		var made = new (ModelMesh Mesh, float Error, List<string> Warnings)[steps.Count];
		Parallel.For( 0, made.Length, new ParallelOptions { CancellationToken = token }, i =>
		{
			var (step, warnings) = (steps[i], new List<string>());
			var mesh = meshes[step.Source].Mesh.Simplify( options[step.Level] with { Reduction = step.Reduction }, out var error, warnings.Add );
			mesh.RemoveMorphs();
			made[i] = (mesh, error, warnings);
		} );

		var lods = new AutoLod[steps.Count];
		for ( var i = 0; i < lods.Length; i++ )
		{
			var (level, source, before, reduction) = steps[i];
			if ( before >= 0 && lods[before] is null ) continue;

			var (name, count) = (meshes[source].Name, made[i].Mesh.Mesh.FaceSizes.Length);
			foreach ( var warning in made[i].Warnings ) report( level, CompileSeverity.Warning, $"{name}: {warning}" );
			if ( count == 0 )
			{
				report( level, CompileSeverity.Warning, $"Nothing is left of {name} once it's simplified, so this level doesn't have it" );
				continue;
			}
			var expected = Math.Max( 1, (int)(TrianglesOf( meshes[source].Mesh ) * reduction) );
			if ( count > expected * 2 && count > expected + 10 )
				report( level, CompileSeverity.Warning, $"{name} still has {count} triangles rather than about {expected}. Seams and borders may be in the way: try Permissive Simplification, or without Protect UV Seams or Lock Border Vertices" );
			lods[i] = new( level, source, made[i].Mesh, made[i].Error + (before < 0 ? 0 : lods[before].Error) );
		}
		foreach ( var level in steps.Select( x => x.Level ).Distinct() )
		{
			if ( !Array.Exists( lods, x => x?.Level == level ) ) report( level, CompileSeverity.Error, "Nothing is left of any of its meshes once they're simplified. Make the reduction less, or leave out fewer materials" );
		}
		return [.. lods.Where( x => x is not null )];
	}

	/// <summary>How far away an automatic level starts when the document doesn't say.</summary>
	/// <param name="error">The most of its meshes' errors.</param>
	public static float DistanceOf( int level, float error ) => Math.Max( Math.Min( error * 500, 100 ), 2 * level );

	static List<Step> Plan( IReadOnlyList<Kv3Value> groups, IReadOnlyList<(string Name, ModelMesh Mesh)> meshes, LodSimplification[] options )
	{
		// What each level has: a mesh as it is, or one that a step makes
		var levels = new List<(int Source, int Step)>[groups.Count];
		var steps = new List<Step>();
		for ( var level = 0; level < levels.Length; level++ )
		{
			var (group, kept) = (groups[level], new List<(int Source, int Step)>());
			levels[level] = kept;
			var before = Math.Max( 0, level - 1 );
			while ( before > 0 && levels[before].Count == 0 ) before--;
			if ( options[level] is null || HasOwnMeshes( group ) )
			{
				var names = group.GetArray( "meshes" ).Select( x => x.AsString() ).ToHashSet( StringComparer.OrdinalIgnoreCase );
				for ( var i = 0; i < meshes.Count; i++ )
				{
					if ( names.Contains( meshes[i].Name ) ) kept.Add( (i, -1) );
				}
			}
			else kept.AddRange( levels[before] );
			if ( options[level] is null ) continue;

			for ( var i = 0; i < kept.Count; i++ )
			{
				var (source, step) = kept[i];
				kept[i] = (source, steps.Count);
				steps.Add( new( level, source, step, (step < 0 ? 1 : steps[step].Reduction) * options[level].Reduction ) );
			}
		}
		return steps;
	}

	static int TrianglesOf( ModelMesh mesh ) => mesh.Mesh.FaceSizes.Sum( x => x - 2 );
}
