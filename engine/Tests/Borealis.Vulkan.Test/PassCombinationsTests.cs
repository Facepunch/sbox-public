using Borealis.Backend;
using Sandbox.ShaderCompiler;

namespace BorealisVulkanTests;

/// <summary>
/// The combinations a check compiles a module's stage with (<see cref="PassCombinations"/>): all of a few; else every pair of
/// combos at every pair of values, so two features that only break together are compiled together; never one the rules forbid.
/// </summary>
[TestClass]
public class PassCombinationsTests
{
	static readonly Func<Dictionary<string, int>, bool> Any = _ => true;

	[TestMethod]
	public void FewCombinationsAreAllChecked()
	{
		var sets = PassCombinations.ToCheck( [("S_A", 0, 1), ("S_B", 0, 1)], Any );
		Assert.AreEqual( 4, sets.Count );
		Assert.IsTrue( sets[0].Values.All( v => v == 0 ), "the first values first" );
		Assert.IsTrue( sets.Any( s => s["S_A"] == 1 && s["S_B"] == 1 ), "both together" );
	}

	[TestMethod]
	public void ManyCombinationsCoverEveryPair()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("S_A", 0, 1), ("S_B", 0, 1), ("S_C", 0, 2), ("S_D", 0, 1), ("S_E", 0, 1), ("D_F", 0, 1) };
		var sets = PassCombinations.ToCheck( combos, Any );
		Assert.IsTrue( sets[0].Values.All( v => v == 0 ), "the first values first" );
		Assert.IsTrue( sets.Count < 96, $"{sets.Count}: fewer than every combination" );
		for ( int i = 0; i < combos.Count; i++ )
		{
			for ( int j = i + 1; j < combos.Count; j++ )
			{
				for ( int a = combos[i].Min; a <= combos[i].Max; a++ )
				{
					for ( int b = combos[j].Min; b <= combos[j].Max; b++ )
					{
						var (x, y) = (combos[i].Name, combos[j].Name);
						Assert.IsTrue( sets.Any( s => s[x] == a && s[y] == b ), $"{x}={a} with {y}={b}" );
					}
				}
			}
		}
	}

	[TestMethod]
	public void CombinationsTheRulesForbidAreLeftOut()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("S_A", 0, 1), ("S_B", 0, 1), ("S_C", 0, 1), ("S_D", 0, 1) };
		var sets = PassCombinations.ToCheck( combos, v => !(v["S_A"] == 1 && v["S_B"] == 1) );
		Assert.IsFalse( sets.Any( s => s["S_A"] == 1 && s["S_B"] == 1 ) );
		Assert.IsTrue( sets.Any( s => s["S_A"] == 1 && s["S_C"] == 1 ) && sets.Any( s => s["S_B"] == 1 && s["S_D"] == 1 ), "the other pairs are still checked" );
	}

	/// <summary>
	/// A rule that needs one combo's others set (<c>Requires1( A, B, C )</c>) leaves no pair some allowed combination has
	/// unchecked: when the greedy choice and the pair alone are both refused, the others are searched for an allowed one.
	/// </summary>
	[TestMethod]
	public void EveryPairAnAllowedCombinationHasIsChecked()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("A", 0, 1), ("B", 0, 1), ("C", 0, 1), ("D", 0, 1) };
		static bool Requires( Dictionary<string, int> v ) => v["A"] == 0 || (v["B"] == 1 && v["C"] == 1);
		var sets = PassCombinations.ToCheck( combos, Requires );
		Assert.IsTrue( sets.All( Requires ) );
		for ( int n = 0; n < 16; n++ )
		{
			var all = new Dictionary<string, int> { ["A"] = n & 1, ["B"] = (n >> 1) & 1, ["C"] = (n >> 2) & 1, ["D"] = (n >> 3) & 1 };
			if ( !Requires( all ) ) continue;
			foreach ( var x in all.Keys )
			{
				foreach ( var y in all.Keys.Where( y => string.CompareOrdinal( x, y ) < 0 ) )
					Assert.IsTrue( sets.Any( s => s[x] == all[x] && s[y] == all[y] ), $"{x}={all[x]} with {y}={all[y]}" );
			}
		}
	}

	/// <summary>Ranges at the ends of int are checked at both ends, without wrapping or overflowing.</summary>
	[TestMethod]
	public void RangesAtTheEndsOfIntTerminate()
	{
		var sets = PassCombinations.ToCheck( [("S_A", int.MaxValue - 8, int.MaxValue), ("S_B", 0, 1)], Any );
		Assert.IsTrue( sets.Any( s => s["S_A"] == int.MaxValue ) && sets.Any( s => s["S_A"] == int.MaxValue - 8 ) );
		Assert.IsTrue( sets.Any( s => s["S_A"] == int.MaxValue && s["S_B"] == 1 ) );

		var wide = PassCombinations.ToCheck( [("S_W", 0, int.MaxValue)], Any );
		Assert.IsTrue( wide.Count >= 2 && wide.Any( s => s["S_W"] == 0 ) && wide.Any( s => s["S_W"] == int.MaxValue ), string.Join( ",", wide.Select( s => s["S_W"] ) ) );
	}

	/// <summary>A combo of 17 values with a switch is checked at every value with the switch on (QUALITY == 15 included).</summary>
	[TestMethod]
	public void EveryValueOfATractableRangeIsChecked()
	{
		var sets = PassCombinations.ToCheck( [("QUALITY", 0, 16), ("ENABLED", 0, 1)], Any );
		for ( int q = 0; q <= 16; q++ ) Assert.IsTrue( sets.Any( s => s["QUALITY"] == q && s["ENABLED"] == 1 ), $"QUALITY={q} with ENABLED=1" );
	}

	/// <summary>A pair whose only allowed combination lies past the search budget is told as unchecked, not left out silently.</summary>
	[TestMethod]
	public void APairTheSearchGaveUpOnIsTold()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("A", 0, 1) };
		for ( int i = 0; i < 14; i++ ) combos.Add( ($"O{i}", 0, 1) );
		// A only with every other combo set: the one allowed combination is the search's last
		bool Usable( Dictionary<string, int> v ) => v["A"] == 0 || combos.Skip( 1 ).All( c => v[c.Name] == 1 );
		var told = new List<string>();
		var sets = PassCombinations.ToCheck( combos, Usable, unchecked_: told.Add );
		Assert.IsTrue( sets.All( Usable ) );
		Assert.IsTrue( told.Count > 0 && told.TrueForAll( p => p.StartsWith( "A=1", StringComparison.Ordinal ) ), string.Join( "; ", told ) );
	}

	/// <summary>
	/// A mount puts every stage of a combination some material uses before any stage of a shader no material names: a used
	/// material's depth stage comes before an unused shader's default stage.
	/// </summary>
	[TestMethod]
	public void MountOrderPutsUsedMaterialsFirst()
	{
		var usedDepth = (Rank: 1, Set: 0, Module: (PassModule)null, Shader: "used", Kind: StageKind.Vertex, Values: new Dictionary<string, int>());
		var unusedDefault = (Rank: 0, Set: PassModules.MaxMountFeatureSets, Module: (PassModule)null, Shader: "unused", Kind: StageKind.Vertex, Values: new Dictionary<string, int>());
		Assert.IsTrue( PassModules.Order( usedDepth ).CompareTo( PassModules.Order( unusedDefault ) ) < 0 );
	}
}
