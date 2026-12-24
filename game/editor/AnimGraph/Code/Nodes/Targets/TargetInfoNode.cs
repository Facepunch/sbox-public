using System.Text.Json.Serialization;

namespace Editor.AnimGraph.Nodes;

/// <summary>
/// Extracts an angle, distance, or delta-orientation component from a target relative to the character or another target.
/// <br/><br/><b>Use when:</b>&#160;Driving animation parameters from a target's relative direction, distance, or orientation.
/// <br/><b>Important:</b>&#160;<b>Is World Space Target</b> applies to both transform targets. Bone targets use the character pose.
/// </summary>
[Title( "Target Info" ), Group( "Values" ), Icon( "info" )]
public class TargetInfoNode : Node
{
	[Input( typeof( TargetLink ) )]
	public NodeInput Target { get; set; }

	/// <summary>Optional origin and orientation for the measurement. Defaults to the character.</summary>
	[Input( typeof( TargetLink ) )]
	public NodeInput RelativeTo { get; set; }

	[Property]
	public GraphBuilder.TargetInfoType Info { get; set; } = GraphBuilder.TargetInfoType.Distance;

	[Property]
	public bool IsWorldSpaceTarget { get; set; } = true;

	[Output( typeof( FloatLink ) )]
	[JsonIgnore]
	public object Result => default;


	internal override GraphBuilder.Node Compile( Compiler compiler )
	{
		var input = compiler.EmitValue( this, Target );
		if ( input is null )
		{
			compiler.Warn( "Target Info has no Target connected" );
			return compiler.ConstFloat( 0.0f );
		}

		return compiler.Builder.TargetInfo( input, Info, compiler.EmitValue( this, RelativeTo ), IsWorldSpaceTarget );
	}

}
