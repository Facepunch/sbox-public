namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// Fits a model's hand to the one motion controllers move: where its wrist is and faces, and how long its fingers are next to
/// that one's.
/// </summary>
static class ModelHand
{
	static readonly string[] fingers = ["AnimVrFinger_Thumb", "AnimVrFinger_Index", "AnimVrFinger_Middle", "AnimVrFinger_Ring", "AnimVrFinger_Pinky"];

	/// <summary>How long each finger of a controller's hand is, along its bones.</summary>
	static readonly float[] lengths = [4.07035f, 3.71587f, 4.02625f, 3.59253f, 2.59333f];

	/// <summary>How far the end of each is from the middle of the knuckles.</summary>
	static readonly float[] reaches = [3.34318f, 3.94154f, 3.90042f, 3.54783f, 3.05139f];

	sealed record Finger( ModelNode Node, ModelNode[] Bones, (int Finger, float Weight)[] Targets )
	{
		public string Knuckle => Bones[^1].Data.GetString( "bone" );

		/// <summary>The finger that moves it most, the last of them if there are more.</summary>
		public int Main => Targets.Aggregate( ( most, x ) => x.Weight >= most.Weight ? x : most ).Finger;

		public bool HasThumb => Targets.Any( x => x is { Finger: 0, Weight: > 0 } );
	}

	/// <summary>The settings of a hand, or null if there's something wrong with them.</summary>
	public static Kv3Value Settings( ModelContents model, ModelNode node )
	{
		var wrists = Inside( node, "Wrist Bone" ).Select( x => x.Data.GetString( "bone" ) ).ToArray();
		var chains = Inside( node, "Finger Chain" ).Select( x => new Finger( x, Inside( x, "Finger Bone" ),
			[.. Inside( x, "Finger Source" ).Select( y => (y.Data.GetInt( "index" ), y.Data.GetFloat( "weight", 1 )) )] ) ).ToArray();
		if ( !Check( model, node, wrists, chains ) ) return null;

		Transform PlaceOf( string bone ) => model.Bones.Find( bone )?.World ?? Transform.Zero;

		// The palm is as wide as the two knuckles furthest apart are, without the thumb's
		var palm = chains.Where( x => !x.HasThumb ).OrderBy( x => x.Main ).ToArray();
		var (first, second, width) = ("", "", 0f);
		for ( var i = 0; i < palm.Length; i++ )
		{
			for ( var j = i + 1; j < palm.Length; j++ )
			{
				var distance = PlaceOf( palm[i].Knuckle ).Position.Distance( PlaceOf( palm[j].Knuckle ).Position );
				if ( distance > width ) (first, second, width) = (palm[i].Knuckle, palm[j].Knuckle, distance);
			}
		}
		if ( width == 0 )
		{
			model.Error( "It needs two fingers besides the thumb with knuckles that aren't in the same place", node );
			return null;
		}

		var wrist = wrists.Aggregate( Vector3.Zero, ( sum, x ) => sum + PlaceOf( x ).Position ) / wrists.Length;
		var (one, other) = (PlaceOf( first ).Position, PlaceOf( second ).Position);
		var knuckles = (one + other) / 2;
		var forward = (knuckles - wrist).Normal;
		var up = Vector3.Cross( (one - wrist).Normal, (other - wrist).Normal ).Normal;
		up = Vector3.Cross( Vector3.Cross( forward, up ), forward ).Normal;

		return new Kv3ObjectValue
		{
			{ "m_wristBones", Kv3Format.List( wrists, Wrist ) },
			{ "m_fingers", Kv3Format.List( chains, Chain ) },
			{ "m_name", node.Name },
			{ "m_outerKnuckle1", first },
			{ "m_outerKnuckle2", second },
			{ "m_eHand", node.Data.GetInt( "handtype" ) == 0 ? "AnimVRHand_Left" : "AnimVRHand_Right" },
		};

		Kv3Value Wrist( string name )
		{
			var bone = PlaceOf( name );
			return new Kv3ObjectValue
			{
				{ "m_name", name },
				{ "m_vForwardLS", Kv3Format.Vector( bone.Rotation.Inverse * forward ) },
				{ "m_vUpLS", Kv3Format.Vector( bone.Rotation.Inverse * up ) },
				{ "m_vOffset", Kv3Format.Vector( wrist - bone.Position ) },
			};
		}

		Kv3Value Chain( Finger finger )
		{
			var data = finger.Node.Data;
			var isThumb = finger.Main == 0;
			var tip = PlaceOf( data.GetString( "tipparentbone" ) ).PointToWorld( data.GetVector3( "tipoffset" ) );
			var length = isThumb ? LengthOf( finger, tip ) : tip.Distance( knuckles );
			var usual = finger.Targets.Sum( x => (isThumb ? lengths : reaches)[x.Finger] * x.Weight );
			return new Kv3ObjectValue
			{
				{ "m_targets", Kv3Format.List( finger.Targets, x => new Kv3ObjectValue { { "m_nFingerIndex", fingers[x.Finger] }, { "m_flFingerWeight", x.Weight } } ) },
				{ "m_bones", Kv3Format.List( finger.Bones, x => new Kv3ObjectValue
				{
					{ "m_boneName", x.Data.GetString( "bone" ) },
					{ "m_hingeAxis", Kv3Format.Vector( x.Data.GetVector3( "axis", Vector3.Up ) ) },
					{ "m_vCapsulePos1", Kv3Format.Vector( x.Data.GetVector3( "capsulepos1" ) ) },
					{ "m_vCapsulePos2", Kv3Format.Vector( x.Data.GetVector3( "capsulepos2", Vector3.Forward ) ) },
					{ "m_flMinAngle", x.Data.GetFloat( "minangle", -180 ) },
					{ "m_flMaxAngle", x.Data.GetFloat( "maxangle", 180 ) },
					{ "m_flRadius", x.Data.GetFloat( "radius", 0.5f ) },
				} ) },
				{ "m_name", finger.Node.Name },
				{ "m_tipParentBoneName", data.GetString( "tipparentbone" ) },
				{ "m_vTipOffset", Kv3Format.Vector( data.GetVector3( "tipoffset" ) ) },
				{ "m_metacarpalBoneName", data.GetString( "metacarpalbone" ) },
				{ "m_vSplayHingeAxis", Kv3Format.Vector( data.GetVector3( "splayaxis", Vector3.Left ) ) },
				{ "m_flSplayMinAngle", data.GetFloat( "splaymin", -180 ) },
				{ "m_flSplayMaxAngle", data.GetFloat( "splaymax", 180 ) },
				{ "m_flFingerScaleRatio", usual > 0 ? length / usual : 1 },
			};
		}

		// From its end back to its knuckle, which is the last of its bones
		float LengthOf( Finger finger, Vector3 end )
		{
			var length = 0f;
			foreach ( var bone in finger.Bones )
			{
				var next = PlaceOf( bone.Data.GetString( "bone" ) ).Position;
				length += end.Distance( next );
				end = next;
			}
			return length;
		}
	}

	static ModelNode[] Inside( ModelNode node, string kind ) => [.. node.InFolders.Where( x => x.Kind == kind )];

	static bool Check( ModelContents model, ModelNode node, string[] wrists, Finger[] chains )
	{
		var isValid = true;
		if ( wrists.Length == 0 ) Fail( "It needs a wrist bone", node );
		foreach ( var wrist in wrists ) CheckBone( wrist, "wrist bone", node );
		if ( chains.Length < 2 ) Fail( "It needs at least two fingers", node );
		foreach ( var chain in chains )
		{
			if ( chain.Targets.Length == 0 ) Fail( "It has no finger source", chain.Node );
			if ( chain.Targets.Any( x => x.Finger < 0 || x.Finger >= fingers.Length ) ) Fail( "One of its finger sources isn't a finger", chain.Node );
			if ( chain.Node.Data.GetString( "metacarpalbone" ) is { Length: > 0 } metacarpal ) CheckBone( metacarpal, "metacarpal bone", chain.Node );
			if ( chain.Bones.Length == 0 ) Fail( "It has no bones", chain.Node );
			foreach ( var bone in chain.Bones ) CheckBone( bone.Data.GetString( "bone" ), "bone", chain.Node );
			if ( chain.Node.Data.GetString( "tipparentbone" ).Length == 0 ) Fail( "It doesn't say which bone its tip is on", chain.Node );
		}
		return isValid;

		void CheckBone( string name, string what, ModelNode on )
		{
			if ( model.Bones.Find( name ) is null ) Fail( $"Its {what} \"{name}\" isn't in the model", on );
		}

		void Fail( string message, ModelNode on )
		{
			model.Error( message, on );
			isValid = false;
		}
	}
}
