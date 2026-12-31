using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// The controllers games set, and the rules that turn those into how far each morph target moves. What's stereo has a left
/// and a right half, which are controllers and targets of their own.
/// </summary>
sealed class FlexRules
{
	const string Right = "right_", Left = "left_";

	/// <summary>What the halves of a target end with.</summary>
	public const string RightSuffix = "R", LeftSuffix = "L";

	readonly record struct Controller( string Name, float Min, float Max );

	sealed class Target
	{
		public string Name { get; init; }

		/// <summary>Which half of the mesh each vertex is on is known, so there can be two of it.</summary>
		public bool CanSplit { get; set; }

		public bool IsSplit { get; set; }

		/// <summary>Null when nothing moves it.</summary>
		public List<FlexInstruction> Rule { get; set; }
	}

	readonly List<Target> targets = [];
	readonly List<Controller> controllers = [];

	/// <summary>The targets as the engine has them, halves apart.</summary>
	readonly List<(string Name, List<FlexInstruction> Rule)> compiled = [];

	/// <summary>The morph targets there are deltas for, and whether each is in two halves.</summary>
	public IEnumerable<(string Name, bool IsSplit)> Targets => targets.Select( x => (x.Name, x.IsSplit) );

	public FlexRules( SourceMesh mesh, IReadOnlyList<SourceMorphControl> controls, IReadOnlyList<SourceMorphRule> rules, Action<string> warning )
	{
		foreach ( var shape in mesh.Shapes ) FindOrAdd( shape.Name );
		if ( mesh.FindStream( "balance" ) is not null )
		{
			// A target the artist made both halves of is used as it is
			foreach ( var target in targets ) target.CanSplit = Find( target.Name + LeftSuffix ) is null && Find( target.Name + RightSuffix ) is null;
		}

		var known = controls.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, expression) in rules )
		{
			var target = FindOrAdd( name );
			try
			{
				target.Rule = Parse( name, expression, known );
			}
			catch ( CompileException exception )
			{
				warning( $"The rule for the morph \"{name}\" is left out: {exception.Message}" );
			}
		}

		var stereo = controls.Where( x => x.Stereo ).Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		Split( stereo );
		foreach ( var control in Order( controls ) )
		{
			if ( control.Stereo ) controllers.AddRange( [new( Right + control.Name, control.Min, control.Max ), new( Left + control.Name, control.Min, control.Max )] );
			else controllers.Add( new( control.Name, control.Min, control.Max ) );
		}
		foreach ( var target in targets )
		{
			// One that isn't in halves goes by the left of those that are
			var left = SideOf( target, Left, LeftSuffix, stereo );
			compiled.Add( (target.IsSplit ? target.Name + LeftSuffix : target.Name, left) );
			if ( target.IsSplit ) compiled.Add( (target.Name + RightSuffix, SideOf( target, Right, RightSuffix, stereo )) );
		}
	}

	Target Find( string name ) => targets.Find( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );

	Target FindOrAdd( string name )
	{
		if ( Find( name ) is { } known ) return known;
		var added = new Target { Name = name };
		targets.Add( added );
		return added;
	}

	List<FlexInstruction> Parse( string target, string expression, HashSet<string> controls )
	{
		// The name of a target can have anything in it, unlike those in an expression
		if ( target.Equals( expression, StringComparison.OrdinalIgnoreCase ) && controls.Contains( target ) ) return [new( FlexOperator.FETCH1, target )];

		var rule = FlexExpression.Parse( expression );
		foreach ( var instruction in rule )
		{
			if ( instruction.Name is not { } name ) continue;
			var isTarget = instruction.Operator == FlexOperator.FETCH2;
			if ( isTarget ? Find( name ) is null : !controls.Contains( name ) ) throw new CompileException( $"there's no {(isTarget ? "morph" : "control")} called \"{name}\" for \"{expression}\"" );
		}
		return rule;
	}

	/// <summary>A target is in halves when it moves with something that is, or something else moves with it.</summary>
	void Split( HashSet<string> stereo )
	{
		foreach ( var target in targets )
		{
			foreach ( var instruction in target.Rule ?? [] )
			{
				if ( instruction.Name is not { } name ) continue;
				if ( instruction.Operator != FlexOperator.FETCH2 ) target.IsSplit |= target.CanSplit && stereo.Contains( name );
				else if ( Find( name ) is { CanSplit: true } other )
				{
					other.IsSplit = true;
					target.IsSplit |= target.CanSplit;
				}
			}
		}
	}

	/// <summary>A target's rule with the controllers and targets of one side.</summary>
	List<FlexInstruction> SideOf( Target target, string controller, string suffix, HashSet<string> stereo ) => target.Rule?.ConvertAll( x => x.Name switch
	{
		null => x,
		var name when x.Operator == FlexOperator.FETCH2 => Find( name ) is { IsSplit: true } other ? x with { Name = other.Name + suffix } : x,
		var name => stereo.Contains( name ) ? x with { Name = controller + name } : x,
	} );

	/// <summary>Controls that are the halves of one come one after the other, the right one first: what sets them relies on it.</summary>
	static IEnumerable<SourceMorphControl> Order( IReadOnlyList<SourceMorphControl> controls )
	{
		var done = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var control in controls )
		{
			var name = control.Name;
			var side = name.StartsWith( Right, StringComparison.Ordinal ) ? Right : name.StartsWith( Left, StringComparison.Ordinal ) ? Left : null;
			var other = side is null ? null : Find( (side == Right ? Left : Right) + name[side.Length..] );
			foreach ( var each in other is null ? [control] : side == Right ? (SourceMorphControl[])[control, other] : [other, control] )
			{
				if ( done.Add( each.Name ) ) yield return each;
			}
		}

		SourceMorphControl Find( string name ) => controls.FirstOrDefault( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>Adds them to a morph set.</summary>
	public void Write( Kv3ObjectValue data )
	{
		var numbers = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < compiled.Count; i++ ) numbers.TryAdd( compiled[i].Name, i );
		var controllerNumbers = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < controllers.Count; i++ ) controllerNumbers.TryAdd( controllers[i].Name, i );

		data.Add( "m_FlexDesc", Kv3Format.List( compiled, x => new Kv3ObjectValue( [] ) { { "m_szFacs", x.Name } } ) );
		data.Add( "m_FlexControllers", Kv3Format.List( controllers, x => new Kv3ObjectValue( [] ) { { "m_szName", x.Name }, { "m_szType", "default" }, { "min", x.Min }, { "max", x.Max } } ) );
		data.Add( "m_FlexRules", Kv3Format.List( compiled.Where( x => x.Rule is not null ), x => new Kv3ObjectValue( [] )
		{
			{ "m_nFlex", numbers[x.Name] },
			{ "m_FlexOps", Kv3Format.List( x.Rule, x => new Kv3ObjectValue( [] ) { { "m_OpCode", $"FLEX_OP_{x.Operator}" }, { "m_Data", DataOf( x ) } } ) },
		} ) );

		// Constants are floats, the number of a controller for NWay's too, as it's read from the stack
		int DataOf( FlexInstruction instruction ) => instruction switch
		{
			{ Name: null } => BitConverter.SingleToInt32Bits( instruction.Value ),
			{ Operator: FlexOperator.FETCH2 } => numbers[instruction.Name],
			{ Operator: FlexOperator.CONST } => BitConverter.SingleToInt32Bits( controllerNumbers[instruction.Name] ),
			_ => controllerNumbers[instruction.Name],
		};
	}
}
