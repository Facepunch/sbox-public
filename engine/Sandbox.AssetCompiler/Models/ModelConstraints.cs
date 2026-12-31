using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>What makes bones of a model follow others: turn with them, point at them, or take poses that go with theirs.</summary>
static class ModelConstraints
{
	const string Key = "BoneConstraintList";

	public static void Add( ModelContents model, Kv3ObjectValue keys )
	{
		var constraints = InOrder( model );
		if ( constraints.Count > 0 ) keys.Set( Key, Kv3Format.List( constraints, x => Constraint( model, x ) ) );
	}

	/// <summary>In the document's order, but with one that moves bones before those that look at them.</summary>
	static List<ModelNode> InOrder( ModelContents model )
	{
		var sorted = new List<(ModelNode Node, HashSet<ModelBone> Reads)>();
		foreach ( var node in model.Document.In( "AnimConstraintList", "AnimConstraintBase" ) )
		{
			var moves = Moves( model, node );
			var index = sorted.FindIndex( x => x.Reads.Overlaps( moves ) );
			sorted.Insert( index < 0 ? sorted.Count : index, (node, Reads( model, node )) );
		}
		return [.. sorted.Select( x => x.Node )];
	}

	/// <summary>The bones a constraint looks at, and those they're on.</summary>
	static HashSet<ModelBone> Reads( ModelContents model, ModelNode node )
	{
		var names = node.Below.Where( x => x.Kind == "AnimConstraintBoneInput" ).Select( x => x.Data.GetString( "parent_bone" ) );
		var attachments = node.Below.Where( x => x.Kind == "AnimConstraintAttachmentInput" ).Select( x => x.Data.GetString( "parent_attachment" ) );
		if ( node.Kind == "AnimConstraintPoseSpaceBone" ) (names, attachments) = ([], [node.Data.GetArray( "m_targets" ).FirstOrDefault().GetString( "m_sName" )]);

		var bones = new HashSet<ModelBone>();
		foreach ( var name in names.Concat( attachments.SelectMany( x => BonesOf( model, x ) ) ) )
		{
			for ( var bone = model.Bones.Find( name ); bone is not null && bones.Add( bone ); ) bone = bone.Parent;
		}
		return bones;
	}

	static IEnumerable<string> BonesOf( ModelContents model, string attachment ) =>
		model.Document.Find( ModelDocNamespace.Attachment, attachment ) is { } node ? node.InFolders.Where( x => x.Is( "AttachmentBase" ) ).Prepend( node ).Select( x => x.Data.GetString( "parent_bone" ) ) : [];

	/// <summary>The bones a constraint moves, and those on them.</summary>
	static HashSet<ModelBone> Moves( ModelContents model, ModelNode node )
	{
		var names = node.Kind == "AnimConstraintPoseSpaceBone"
			? node.Data.GetArray( "m_slaves" ).Select( x => x.GetString( "m_sName" ) )
			: node.Below.Where( x => x.Kind == "AnimConstraintSlave" ).Select( x => x.Data.GetString( "parent_bone" ) );
		var bones = new HashSet<ModelBone>();
		foreach ( var name in names ) AddWithBelow( model.Bones.Find( name ) );
		return bones;

		void AddWithBelow( ModelBone bone )
		{
			if ( bone is null || !bones.Add( bone ) ) return;
			foreach ( var child in bone.Children ) AddWithBelow( child );
		}
	}

	static Kv3Value Constraint( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		switch ( node.Kind )
		{
			case "AnimConstraintAim":
				return Simple( "CAimConstraint", data.GetVector3( "up_vector", Vector3.Up ), [
					new( "m_qAimOffset", Turn( data, "aim_offset" ) ),
					new( "m_nUpType", data.GetInt( "up_type" ) )] );
			case "AnimConstraintTwist":
				return Simple( "CTwistConstraint", data.GetVector3( "up_vector", Vector3.Up ), [
					new( "m_bInverse", data.GetBool( "inverse" ) ),
					new( "m_qParentBindRotation", Turn( data, "parent_bind_rotation" ) ),
					new( "m_qChildBindRotation", Turn( data, "child_bind_rotation" ) )] );
			case "AnimConstraintTiltTwist":
				return Simple( "CTiltTwistConstraint", default, [
					new( "m_nTargetAxis", data.GetInt( "input_axis" ) ),
					new( "m_nSlaveAxis", data.GetInt( "slave_axis" ) )] );
			case "AnimConstraintMorph":
				return Simple( "CMorphConstraint", default, [
					new( "m_sTargetMorph", data.GetString( "target_morph_control" ) ),
					new( "m_nSlaveChannel", Math.Clamp( data.GetInt( "slave_channel" ), 0, 5 ) ),
					new( "m_flMin", data.GetFloat( "min_value" ) ),
					new( "m_flMax", data.GetFloat( "max_value", 1 ) )] );
			case "AnimConstraintOrient":
				return Simple( "COrientConstraint", default, [] );
			case "AnimConstraintPoint":
				return Simple( "CPointConstraint", default, [] );
			case "AnimConstraintParent":
				// It names its only bone itself, and its angles are around X, Y and Z
				var angles = data.GetVector3( "rotation_offset_xyz" );
				return data.GetString( "constrained_bone" ) is not { Length: > 0 } bone ? Ignored( "It has no constrained bone" )
					: Common( "CParentConstraint", default, [Follower( bone, data.GetFloat( "weight", 1 ), Kv3Format.Vector( data.GetVector3( "translation_offset" ) ), Kv3Format.Quaternion( new Angles( angles.y, angles.z, angles.x ).ToRotation() ) )] );
			case "AnimConstraintPoseSpaceMorph":
				return new Kv3ObjectValue
				{
					{ "_class", "CBoneConstraintPoseSpaceMorph" },
					{ "m_sBoneName", data.GetString( "m_sBoneName" ) },
					{ "m_sAttachmentName", data.GetString( "m_sAttachmentName" ) },
					{ "m_outputMorph", Kv3Format.List( data.GetArray( "m_outputMorph" ), x => x.AsString() ) },
					{ "m_inputList", Poses( "m_outputWeightList", x => (float)x.AsDouble() ) },
					{ "m_bClamp", data.GetBool( "m_bClamp" ) },
					{ "m_eRbfType", data.GetInt( "m_eRbfType" ) },
					{ "m_flFalloff", data.GetFloat( "m_flFalloff", 1 ) },
				};
			case "AnimConstraintPoseSpaceBone":
				return new Kv3ObjectValue
				{
					{ "_class", "CBoneConstraintPoseSpaceBone" },
					{ "m_name", data.GetString( "m_name" ) },
					{ "m_vUpVector", Kv3Format.Vector( data.GetVector3( "m_vUpVector" ) ) },
					{ "m_slaves", Kv3Format.List( data.GetArray( "m_slaves" ), x => new Kv3ObjectValue
					{
						{ "m_nBoneHash", Hash( x ) },
						{ "m_flWeight", x.GetFloat( "m_flWeight" ) },
						{ "m_vBasePosition", Kv3Format.Vector( x.GetVector3( "m_vBasePosition" ) ) },
						{ "m_qBaseOrientation", Kv3Format.Vector( x.GetVector4( "m_qBaseOrientation", new( 0, 0, 0, 1 ) ) ) },
						{ "m_sName", x.GetString( "m_sName" ) },
					} ) },
					{ "m_targets", Kv3Format.List( data.GetArray( "m_targets" ), x => new Kv3ObjectValue
					{
						{ "m_nBoneHash", Hash( x ) },
						{ "m_flWeight", x.GetFloat( "m_flWeight" ) },
						{ "m_vOffset", Kv3Format.Vector( x.GetVector3( "m_vOffset" ) ) },
						{ "m_qOffset", Kv3Format.Vector( x.GetVector4( "m_qOffset", new( 0, 0, 0, 1 ) ) ) },
						{ "m_bIsAttachment", x.GetBool( "m_bIsAttachment" ) },
						{ "m_sName", x.GetString( "m_sName" ) },
					} ) },
					{ "m_inputList", Poses( "m_outputTransformList", Place ) },
					{ "m_eRbfType", data.GetInt( "m_eRbfType" ) },
					{ "m_flFalloff", data.GetFloat( "m_flFalloff", 1 ) },
				};
			default:
				model.Warning( "It isn't a constraint models can have, so it does nothing", node );
				return Kv3NullValue.Instance;
		}

		// One that leaves something out keeps its place in the list
		Kv3Value Ignored( string why )
		{
			model.Warning( $"It does nothing: {why.ToLowerInvariant()}", node );
			return Kv3NullValue.Instance;
		}

		Kv3Value Simple( string type, Vector3 up, Kv3Member[] more )
		{
			var followers = node.Below.Where( x => x.Kind == "AnimConstraintSlave" ).ToArray();
			if ( followers.Any( x => x.Data.GetString( "parent_bone" ).Length == 0 ) ) return Ignored( "One of its outputs has no bone" );
			return Common( type, up, [.. followers.Select( x => Follower( x.Data.GetString( "parent_bone" ), Weight( x ), Origin( x ), Turn( x.Data, "relative_angles" ) ) )], more );
		}

		Kv3Value Common( string type, Vector3 up, Kv3Value[] followers, params Kv3Member[] more )
		{
			var targets = new Kv3ArrayValue();
			foreach ( var input in node.Below.Where( x => x.Kind is "AnimConstraintBoneInput" or "AnimConstraintAttachmentInput" ) )
			{
				var isAttachment = input.Kind == "AnimConstraintAttachmentInput";
				var name = input.Data.GetString( isAttachment ? "parent_attachment" : "parent_bone" );
				if ( name.Length == 0 ) return Ignored( $"One of its inputs has no {(isAttachment ? "attachment" : "bone")}" );
				targets.Add( new Kv3ObjectValue
				{
					{ "m_nBoneHash", new StringToken( name ).Value },
					{ "m_flWeight", Weight( input ) },
					{ "m_vOffset", Origin( input ) },
					{ "m_qOffset", Turn( input.Data, "relative_angles" ) },
					{ "m_bIsAttachment", isAttachment },
					{ "m_sName", "" },
				} );
			}

			return new Kv3ObjectValue( [
				new( "_class", type ),
				new( "m_name", "" ),
				new( "m_vUpVector", Kv3Format.Vector( up ) ),
				new( "m_slaves", new Kv3ArrayValue( followers ) ),
				new( "m_targets", targets ),
				.. more] );
		}

		static float Weight( ModelNode part ) => part.Data.GetFloat( "weight", 1 );

		static Kv3Value Origin( ModelNode part ) => Kv3Format.Vector( part.Data.GetVector3( "relative_origin" ) );

		static Kv3Value Turn( Kv3Value values, string key ) => Kv3Format.Quaternion( values.GetAngles( key ).ToRotation() );

		static Kv3Value Follower( string bone, float weight, Kv3Value origin, Kv3Value turn ) => new Kv3ObjectValue
		{
			{ "m_nBoneHash", new StringToken( bone ).Value },
			{ "m_flWeight", weight },
			{ "m_vBasePosition", origin },
			{ "m_qBaseOrientation", turn },
			{ "m_sName", "" },
		};

		static uint Hash( Kv3Value part ) => (uint)part.Get( "m_nBoneHash" ).AsInteger();

		// What comes out for each place the input can be in
		Kv3Value Poses( string outputs, Func<Kv3Value, Kv3Value> output ) => Kv3Format.List( data.GetArray( "m_inputList" ), x => new Kv3ObjectValue
		{
			{ "m_inputValue", Kv3Format.Vector( x.GetVector3( "m_inputValue" ) ) },
			{ outputs, Kv3Format.List( x.GetArray( outputs ), output ) },
		} );

		// Position, size and rotation, though some leave out the size
		static Kv3Value Place( Kv3Value written )
		{
			var numbers = written.Items().Select( x => (float)x.AsDouble() ).ToList();
			if ( numbers.Count == 7 ) numbers.Insert( 3, 1 );
			return Kv3Format.List( numbers.Count == 8 ? numbers : [0, 0, 0, 1, 0, 0, 0, 1], x => x );
		}
	}
}
