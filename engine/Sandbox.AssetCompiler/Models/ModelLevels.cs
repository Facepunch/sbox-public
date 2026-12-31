using Sandbox.AssetCompiler.ModelMeshes;

namespace Sandbox.AssetCompiler.Models;

/// <summary>A model's levels of detail: the meshes it's drawn with the further away it is.</summary>
sealed class ModelLevels
{
	const int MaxLevels = 8;

	readonly ModelContents model;
	readonly ModelNode[] levels;

	/// <summary>How far each level's surface is from the closest one's, for those that were simplified.</summary>
	readonly float[] errors;

	/// <summary>How far away each level starts. Empty when there's only one.</summary>
	public float[] Distances { get; private set; } = [];

	public ModelLevels( ModelContents model )
	{
		this.model = model;
		levels = [.. model.Document.In( "LODGroupList", "LODGroup" )];
		if ( levels.Length > MaxLevels ) model.Warning( $"There are {levels.Length} levels of detail, and only {MaxLevels} are used", levels[MaxLevels] );
		levels = levels.Length == 1 ? [] : levels[..Math.Min( levels.Length, MaxLevels )];
		errors = new float[levels.Length];
	}

	/// <summary>Makes the meshes of the levels that are simplified automatically.</summary>
	public List<AutoLod> Simplify( IReadOnlyList<BuiltMesh> meshes, CancellationToken token )
	{
		if ( !Enumerable.Range( 0, levels.Length ).Any( IsSimplified ) ) return [];

		var made = AutoLods.Create( [.. levels.Select( x => x.Data )], [.. meshes.Select( x => (x.Name, x.Mesh) )], ( level, severity, message ) =>
		{
			if ( severity == CompileSeverity.Error ) model.Error( message, levels[level] );
			else model.Warning( message, levels[level] );
		}, token );
		foreach ( var lod in made ) errors[lod.Level] = Math.Max( errors[lod.Level], lod.Error );
		return made;
	}

	/// <summary>Whether what a level draws is made from other levels' meshes, which the closest never is.</summary>
	bool IsSimplified( int level ) => level > 0 && AutoLods.IsAutomatic( levels[level].Data );

	/// <summary>Says which levels each mesh is in.</summary>
	public void Assign( IReadOnlyList<BuiltMesh> meshes )
	{
		if ( levels.Length == 0 ) return;

		Distances = new float[levels.Length];
		for ( var i = 1; i < levels.Length; i++ )
		{
			Distances[i] = levels[i].Data.GetFloat( "switch_threshold" );
			if ( Distances[i] <= 0 && IsSimplified( i ) ) Distances[i] = AutoLods.DistanceOf( i, errors[i] );
			if ( Distances[i] >= Distances[i - 1] ) continue;
			model.Warning( $"It starts at {Distances[i]:0.##}, before the level it's after, which starts at {Distances[i - 1]:0.##}", levels[i] );
			Distances[i] = Distances[i - 1];
		}

		var always = model.Document.In( "LODGroupList", "LODGroupAll" ).ToArray();
		foreach ( var mesh in meshes )
		{
			if ( mesh.OnlyLevel is { } only )
			{
				mesh.Levels = 1 << only;
				continue;
			}

			var isInAll = always.Any( mesh.IsIn );
			mesh.Levels = 0;
			for ( var i = 0; i < levels.Length; i++ )
			{
				if ( isInAll || (!IsSimplified( i ) && mesh.IsIn( levels[i] )) ) mesh.Levels |= 1 << i;
			}
			if ( mesh.Levels == 0 ) model.Warning( "It's in none of the levels of detail, so it's never drawn. An LODGroupAll has what's in all of them", mesh.Node );
		}
	}
}
