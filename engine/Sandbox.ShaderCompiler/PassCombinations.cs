namespace Sandbox.ShaderCompiler;

/// <summary>
/// Select valid stage variants for shader checks. Small sets are exhaustive. Larger sets start at the first values
/// and cover pairs, sampling wide combo ranges up to <see cref="MaxValues"/> values. A pair that reaches the search
/// limit is reported as unchecked.
/// </summary>
public static class PassCombinations
{
	/// <summary>Up to this many combinations, a check compiles them all.</summary>
	public const int EveryUpTo = 8;

	/// <summary>The most values of one combo a check takes.</summary>
	public const int MaxValues = 64;

	/// <summary>Combinations tried in looking for an allowed one that has a pair, before the pair is taken to be forbidden.</summary>
	const int MaxSearch = 4096;

	/// <summary>The combinations to compile <paramref name="stage"/> of <paramref name="module"/> with (see <see cref="PassCombinations"/>).</summary>
	public static List<Dictionary<string, int>> ToCheck( PassModule module, StageKind stage, int everyUpTo = EveryUpTo, Action<string> unchecked_ = null )
	{
		if ( !module.Has( stage ) ) return [];
		var declared = module.Combos( stage );
		// A GPU-driven form made from embedded source (EmbeddedGpuDriven) isn't the module's to check: where it doesn't compile, draws stay CPU-driven
		var generated = module.GeneratesGpuDriven;
		var combos = declared.Select( c => (c.Name, c.Min, Max: generated && c.Name == PassModule.GpuDrivenCombo ? c.Min : Math.Max( c.Min, c.Max )) ).ToList();
		bool Usable( Dictionary<string, int> values ) => !SlangCompiler.OtherModes( declared, values ) && module.AllowsStatic( stage, values ) && module.Allows( stage, values ) && module.Has( stage, values );
		return ToCheck( combos, Usable, everyUpTo, unchecked_ );
	}

	/// <summary>The values of a combo a check takes: all of them, or at most <see cref="MaxValues"/> from first to last.</summary>
	internal static int[] Values( int min, int max )
	{
		var width = (long)max - min + 1;
		if ( width <= MaxValues ) return [.. Enumerable.Range( 0, (int)width ).Select( i => (int)(min + (long)i) )];
		return [.. Enumerable.Range( 0, MaxValues ).Select( i => (int)(min + (width - 1) * i / (MaxValues - 1)) ).Distinct()];
	}

	/// <summary>
	/// The combinations of <paramref name="combos"/> to check: all of them up to <paramref name="everyUpTo"/>, else all pairs;
	/// each taken only when <paramref name="usable"/>.
	/// </summary>
	public static List<Dictionary<string, int>> ToCheck( IReadOnlyList<(string Name, int Min, int Max)> combos, Func<Dictionary<string, int>, bool> usable, int everyUpTo = EveryUpTo, Action<string> unchecked_ = null )
	{
		var values = combos.Select( c => Values( c.Min, Math.Max( c.Min, c.Max ) ) ).ToArray();
		var sets = new List<Dictionary<string, int>>();
		var seen = new HashSet<string>( StringComparer.Ordinal );
		Dictionary<string, int> Make( int[] at ) => Enumerable.Range( 0, combos.Count ).ToDictionary( k => combos[k].Name, k => values[k][at[k]], StringComparer.Ordinal );
		bool Add( int[] at )
		{
			var set = Make( at );
			if ( !usable( set ) ) return false;
			if ( seen.Add( string.Join( ',', at ) ) ) sets.Add( set );
			return true;
		}

		// How many combinations, counted only up to past the limit
		long count = 1;
		foreach ( var v in values )
		{
			count *= v.Length;
			if ( count > everyUpTo ) break;
		}

		if ( count <= everyUpTo )
		{
			// Every combination, the first values first, the last combo changing fastest
			var at = new int[combos.Count];
			while ( true )
			{
				Add( (int[])at.Clone() );
				var i = combos.Count - 1;
				for ( ; i >= 0; i-- )
				{
					if ( ++at[i] < values[i].Length ) break;
					at[i] = 0;
				}

				if ( i < 0 ) return sets;
			}
		}

		var first = new int[combos.Count];
		Add( first );
		if ( combos.Count == 1 )
		{
			for ( int v = 1; v < values[0].Length; v++ ) Add( [v] );
			return sets;
		}

		// All pairs, greedily: each set made for the first pair still uncovered, its other combos chosen to cover the most
		// pairs still uncovered with the combos already chosen. When the rules refuse that, the other combos are searched
		// for an allowed combination with the pair; a pair none has is left out
		var uncovered = new HashSet<(int, int, int, int)>();
		for ( int i = 0; i < combos.Count; i++ )
		{
			for ( int j = i + 1; j < combos.Count; j++ )
			{
				for ( int a = 0; a < values[i].Length; a++ )
				{
					for ( int b = 0; b < values[j].Length; b++ ) uncovered.Add( (i, a, j, b) );
				}
			}
		}

		void Cover( int[] at )
		{
			for ( int i = 0; i < at.Length; i++ )
			{
				for ( int j = i + 1; j < at.Length; j++ ) uncovered.Remove( (i, at[i], j, at[j]) );
			}
		}

		if ( sets.Count > 0 ) Cover( first );
		while ( uncovered.Count > 0 )
		{
			var (pi, pa, pj, pb) = uncovered.First();
			uncovered.Remove( (pi, pa, pj, pb) );
			var at = new int[combos.Count];
			var set = new bool[combos.Count];
			(at[pi], at[pj], set[pi], set[pj]) = (pa, pb, true, true);
			for ( int k = 0; k < combos.Count; k++ )
			{
				if ( set[k] ) continue;
				var (best, bestCovers) = (0, -1);
				for ( int v = 0; v < values[k].Length; v++ )
				{
					var covers = 0;
					for ( int m = 0; m < combos.Count; m++ )
					{
						if ( set[m] && uncovered.Contains( m < k ? (m, at[m], k, v) : (k, v, m, at[m]) ) ) covers++;
					}

					if ( covers > bestCovers ) (best, bestCovers) = (v, covers);
				}

				(at[k], set[k]) = (best, true);
			}

			if ( Add( at ) || Search( at, pi, pj ) )
			{
				Cover( at );
			}
		}

		return sets;

		// An allowed combination with the pair at pi and pj: the other combos' values tried in turn (odometer), at most MaxSearch
		bool Search( int[] at, int pi, int pj )
		{
			var others = Enumerable.Range( 0, combos.Count ).Where( k => k != pi && k != pj ).ToArray();
			foreach ( var k in others ) at[k] = 0;
			for ( int tries = 0; tries < MaxSearch; tries++ )
			{
				if ( Add( at ) ) return true;
				var n = 0;
				for ( ; n < others.Length; n++ )
				{
					if ( ++at[others[n]] < values[others[n]].Length ) break;
					at[others[n]] = 0;
				}

				if ( n == others.Length ) return false;
			}

			// Not shown forbidden, only not found: said so
			unchecked_?.Invoke( $"{combos[pi].Name}={values[pi][at[pi]]} with {combos[pj].Name}={values[pj][at[pj]]}" );
			return false;
		}
	}
}
