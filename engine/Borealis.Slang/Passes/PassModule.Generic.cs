using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

public sealed partial class PassModule
{
	// A coverage-only generic form has exactly the original's combos, but different code and its own cache file.
	internal bool IsGenericForm { get; private init; }

	readonly ConcurrentDictionary<StageKind, Lazy<(PassModule Module, IReadOnlyList<string> Runtime)?>> generic = new();

	/// <summary>
	/// A stage's generic form (<see cref="GenericCombos"/>), the stand-in a draw draws with while its own variant or pipeline is
	/// made: a module of the same path whose text reads the dynamic combos it declares at run time where it can, and those
	/// combos; a pixel stage that discards drops those pixels by their coverage instead. Compiled with the stage's other
	/// values, without those combos, one compile serves every value of them. Null when it would be the module itself. Made
	/// once per stage.
	/// </summary>
	public (PassModule Module, IReadOnlyList<string> Runtime)? Generic( StageKind stage ) => generic.GetOrAdd( stage, s => new( () => MakeGeneric( s ) ) ).Value;

	(PassModule Module, IReadOnlyList<string> Runtime)? MakeGeneric( StageKind stage )
	{
		if ( !Has( stage ) ) return null;
		var includes = IncludesNow().Select( i => i.Text ).ToList();

		// A combo a rule names stays keyed: a value the rules forbid draws the first combo, which only a variant's lookup knows
		var ruled = rules.TryGetValue( stage, out var stageRules ) ? stageRules.SelectMany( r => r.Arguments ).ToList() : [];
		var candidates = Combos( stage ).Where( c => !c.Static && c.Name != GpuDrivenCombo && Regex.IsMatch( Text, $@"\bDynamicCombo\s*\(\s*{c.Name}\b" )
			&& !ruled.Any( r => Regex.IsMatch( r, $@"\b{c.Name}\b" ) ) ).Select( c => c.Name ).ToList();
		var coverage = stage == StageKind.Pixel && (GenericCombos.Discards( Text ) || includes.Any( GenericCombos.Discards ));
		if ( candidates.Count == 0 && !coverage ) return null;
		if ( GenericCombos.Transform( Text, candidates, includes, coverage ) is not { } form ) return null;
		return (new PassModule( Path, form.Text, searchPaths ) { SurfaceLayout = SurfaceLayout, IsGenericForm = true, Archive = Archive, PackageIdentity = PackageIdentity }, form.Runtime);
	}
}
