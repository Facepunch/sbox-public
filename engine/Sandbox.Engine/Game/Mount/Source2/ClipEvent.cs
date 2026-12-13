using NativeEngine;
using Sandbox.Animation;
using KV = System.Collections.Generic.Dictionary<string, object>;

namespace Sandbox.Mounting;

/// <summary>An event authored in a mounted Source 2 animation, including game-specific fields.</summary>
[Expose]
public sealed class ClipEvent : AnimationEvent
{
	/// <summary>The authored event name or event class.</summary>
	public string Name { get; init; }

	/// <summary>Legacy event options, when present.</summary>
	public string Options { get; init; }

	/// <summary>Original event fields, including game-specific parameters.</summary>
	public IReadOnlyDictionary<string, object> Fields { get; init; }

	internal static void AddLegacy( ClipBuilder clip, KV entry )
	{
		var time = Math.Clamp( Convert.ToSingle( entry.GetValueOrDefault( "m_flCycle" ) ), 0, 1 );
		var duration = Math.Clamp( Convert.ToSingle( entry.GetValueOrDefault( "m_flDuration" ) ), 0, 1 - time );
		clip.AddEvent( time, new ClipEvent
		{
			Name = entry.GetValueOrDefault( "m_sEventName" ) as string,
			Options = entry.GetValueOrDefault( "m_sOptions" ) as string,
			Fields = entry.GetValueOrDefault( "m_EventData" ) as KV
		}, duration );
	}

	// The graph reads typed events. IAnimationEvent and Clip.GetEvents read the original
	// payload as well, even for game-specific types without a graph equivalent.
	internal static void Import( KeyValues3 events )
	{
		if ( events.IsNull ) return;

		var count = events.GetArrayLength();
		for ( int i = 0; i < count; ++i )
		{
			var entry = events.GetArrayElement( i );
			var type = entry.GetMemberString( "_class" );
			if ( type?.StartsWith( "CNm", StringComparison.Ordinal ) != true ) continue;

			float Time( string key ) => entry.FindMember( key ) is { IsNull: false } t ? t.GetMemberFloat( "m_flValue", 0 ) : 0;
			var start = Math.Clamp( Time( "m_flStartTime" ), 0, 1 );
			var duration = Math.Clamp( Time( "m_flDuration" ), 0, 1 - start );
			var name = type == "CNmLegacyEvent" ? entry.GetMemberString( "m_animEventClassName" ) : type;
			var data = KeyValues3.Create();
			string json;
			try
			{
				data.SetToEmptyTable();
				data.SetMemberString( nameof( Name ), name ?? type );
				data.FindOrCreateMember( nameof( Fields ) ).CopyFrom( entry );
				json = EngineGlue.KeyValues3ToJson( data );
			}
			finally { data.DeleteThis(); }

			if ( ConvertGraphEvent( entry, type ) )
			{
				entry.SetMemberFloat( "m_startTime", start );
				entry.SetMemberFloat( "m_duration", duration );
				entry = events.ArrayAddToTail();
			}

			entry.SetToEmptyTable();
			entry.SetMemberString( "_class", "CGenericEvent" );
			entry.SetMemberString( "m_name", "AE_MANAGED_EVENT" );
			entry.SetMemberFloat( "m_startTime", start );
			entry.SetMemberFloat( "m_duration", duration );
			var payload = entry.FindOrCreateMember( "m_eventData" );
			payload.SetToEmptyTable();
			payload.SetMemberString( "Type", typeof( ClipEvent ).FullName );
			payload.SetMemberString( "Data", json );
		}
	}

	static bool ConvertGraphEvent( KeyValues3 entry, string type )
	{
		switch ( type )
		{
			case "CNmIDEvent":
			case "CNmOrientationWarpEvent":
				break;
			case "CNmFootEvent":
				entry.SetMemberInt( "m_phase", entry.GetMemberString( "m_phase" ) switch
				{
					"LeftFootDown" => 0,
					"RightFootPassing" => 1,
					"RightFootDown" => 2,
					"LeftFootPassing" => 3,
					_ => 4
				} );
				break;
			case "CNmTransitionEvent":
				entry.SetMemberString( "m_optionalMarkerID", entry.GetMemberString( "m_ID" ) );
				entry.SetMemberInt( "m_rule", entry.GetMemberString( "m_rule" ) switch
				{
					"BlockTransition" => 2,
					"ConditionallyAllowTransition" => 1,
					_ => 0
				} );
				break;
			case "CNmFloatCurveEvent":
				var curve = entry.FindMember( "m_curve" );
				if ( curve.IsNull || curve.FindMember( "m_spline" ).IsNull ) return false;
				var points = curve.FindOrCreateMember( "m_points" );
				points.SetToEmptyArray();
				var spline = curve.FindMember( "m_spline" );
				for ( int i = 0; i < spline.GetArrayLength(); i++ )
				{
					var src = spline.GetArrayElement( i );
					var point = points.ArrayAddToTail();
					point.SetToEmptyTable();
					point.SetMemberFloat( "m_parameter", src.GetMemberFloat( "x", 0 ) );
					point.SetMemberFloat( "m_value", src.GetMemberFloat( "y", 0 ) );
					point.SetMemberFloat( "m_inTangent", src.GetMemberFloat( "m_flSlopeIncoming", 0 ) );
					point.SetMemberFloat( "m_outTangent", src.GetMemberFloat( "m_flSlopeOutgoing", 0 ) );
				}
				break;
			default:
				return false;
		}
		entry.SetMemberString( "_class", "C" + type[3..] );
		return true;
	}
}
