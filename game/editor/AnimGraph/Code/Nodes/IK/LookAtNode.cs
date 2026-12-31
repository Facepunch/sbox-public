using System.Text.Json.Serialization;

namespace Editor.AnimGraph.Nodes;

[Title( "Look At" ), Group( "IK" ), Icon( "visibility" )]
[Description( "Aim a bone chain at a target or vector position, or supply model-space pitch and yaw in degrees." )]
public class LookAtNode : Node
{
	public sealed class ChainBone
	{
		[Property, KeyProperty, Editor( "animgraph.bone" )]
		public string Bone { get; set; } = "";

		[Property, KeyProperty, Range( 0, 1 )]
		public float Weight { get; set; } = 1;
	}

	[Input( typeof( PoseLink ) )]
	public NodeInput Input { get; set; }

	/// <summary>Aim from the reference bone to a world-space transform or a bone in the input pose.</summary>
	[Input( typeof( TargetLink ) )]
	public NodeInput Target { get; set; }

	/// <summary>Supply a model-space position, such as the output of Target Point.</summary>
	[Input( typeof( VectorLink ) ), Title( "Position" )]
	public NodeInput TargetPosition { get; set; }

	[Input( typeof( FloatLink ) ), Group( "Angles" )]
	public NodeInput Pitch { get; set; }

	[Input( typeof( FloatLink ) ), Group( "Angles" )]
	public NodeInput Yaw { get; set; }

	/// <summary>Overall influence from 0 to 1. Defaults to full influence.</summary>
	[Input( typeof( FloatLink ) )]
	public NodeInput Weight { get; set; }

	/// <summary>Auto uses world space for Target and model space for Position. Bone targets always use the input pose.</summary>
	[Property]
	public GraphBuilder.LookAtSpace Space { get; set; }

	/// <summary>The bone that defines where the aim starts, usually the head.</summary>
	[Property, Editor( "animgraph.bone" )]
	public string ReferenceBone { get; set; } = "";

	/// <summary>Rotate the bone's local axes so that +X points along its gaze.</summary>
	[Property]
	public Angles ReferenceAngles { get; set; }

	/// <summary>Start at the end bone and work up towards the root. Weights must decrease or stay equal.</summary>
	[Property]
	public List<ChainBone> Bones { get; set; } = [];

	/// <summary>Maximum horizontal turn from the reference direction in degrees.</summary>
	[Property, Range( 0, 180 )]
	public float YawLimit { get; set; } = 140;

	/// <summary>Maximum vertical turn from the reference direction in degrees.</summary>
	[Property, Range( 0, 180 )]
	public float PitchLimit { get; set; } = 140;

	[Output( typeof( PoseLink ) )]
	[JsonIgnore]
	public object Result => default;

	public override Color PrimaryColor => Color.Parse( "#56b6c2" ).Value;


	internal override GraphBuilder.Node Compile( Compiler compiler )
	{
		var child = compiler.EmitPose( this, Input, "Look At" );
		var target = compiler.EmitValue( this, Target );
		var position = compiler.EmitValue( this, TargetPosition );
		var pitch = compiler.EmitValue( this, Pitch );
		var yaw = compiler.EmitValue( this, Yaw );
		var point = target ?? position;
		var validPoint = (target is null) != (position is null) && pitch is null && yaw is null;
		var validAngles = point is null && pitch is not null && yaw is not null;
		if ( !validPoint && !validAngles )
		{
			compiler.Warn( "Look At requires either Target, Position, or both Pitch and Yaw" );
			return child;
		}

		if ( string.IsNullOrWhiteSpace( ReferenceBone ) || Bones.Count == 0 )
		{
			compiler.Warn( "Look At requires a reference bone and a bone chain" );
			return child;
		}

		var settings = new GraphBuilder.LookAtSettings
		{
			Space = Space,
			ReferenceBone = ReferenceBone,
			ReferenceRotation = Rotation.From( ReferenceAngles ),
			Bones = Bones.Select( bone => new GraphBuilder.LookAtBone( bone.Bone, bone.Weight ) ).ToArray(),
			Weight = compiler.EmitValue( this, Weight ),
			YawLimit = YawLimit,
			PitchLimit = PitchLimit
		};

		return point is not null
			? compiler.Builder.LookAt( child, point, settings )
			: compiler.Builder.LookAt( child, pitch, yaw, settings );
	}

}
