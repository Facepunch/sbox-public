using System.Text;
using System.Text.Json;
using Borealis.Source2.World;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// The events of a clip. Sources have them on tracks of one type each, in frames. The engine wants one list in order, in
/// parts of the clip, and markers from one of the tracks to keep clips in step by.
/// </summary>
static class ClipEvents
{
	/// <summary>What C# gives an event of its own at most, in bytes.</summary>
	const int MaxManagedEventSize = 64 * 1024;

	static readonly string[] footPhases = ["LeftFootDown", "RightFootPassing", "RightFootDown", "LeftFootPassing", "None"];

	static readonly HashSet<string> types =
	[
		"CGenericEvent", "CIDEvent", "CFootEvent", "CTransitionEvent", "CRootMotionEvent", "CFrameSnapEvent",
		"COrientationWarpEvent", "CTargetWarpEvent", "CFloatCurveEvent",
	];

	public static void Write( CompileContext context, Kv3ObjectValue clip, Kv3Value document, int frameCount )
	{
		var last = (float)(frameCount - 1);
		var events = new List<(float Start, Kv3Value Event)>();
		var markers = new List<(float Start, uint Id)>();
		var syncTracks = 0;

		foreach ( var track in document.GetArray( "m_eventTracks" ) )
		{
			if ( track.GetBool( "m_bIsDisabled" ) ) continue;
			var type = track.GetString( "m_eventClassName" );
			if ( !types.Contains( type ) )
			{
				context.Warning( $"There's no type of event called \"{type}\", so its track is left out" );
				continue;
			}

			var isSync = track.GetBool( "m_bIsSyncTrack" );
			if ( isSync ) syncTracks++;
			foreach ( var source in track.GetArray( "m_events" ) )
			{
				if ( type == "CIDEvent" && source.GetString( "m_ID" ).Length == 0 )
				{
					context.Warning( "An event has no m_ID, so it's left out" );
					continue;
				}
				if ( Convert( context, source, type ) is not { } made ) continue;

				var start = source.GetFloat( "m_startTime" );
				var end = start + source.GetFloat( "m_duration" );
				if ( !(end >= 0 && start <= last) )
				{
					context.Warning( $"An event at frame {start} isn't in the clip, which has {frameCount}, so it's left out" );
					continue;
				}
				if ( start < 0 || end > last )
				{
					context.Warning( $"An event from frame {start} to {end} is cut to the clip, which has {frameCount}" );
					(start, end) = (Math.Clamp( start, 0, last ), Math.Clamp( end, 0, last ));
				}

				var at = last > 0 ? start / last : 0;
				Set( made, "m_startTime", at );
				Set( made, "m_duration", last > 0 ? (end - start) / last : 0 );
				events.Add( (at, made) );

				if ( !isSync || syncTracks != 1 ) continue;
				if ( markers.Exists( x => MathF.Abs( x.Start - at ) <= 1e-3f ) ) throw new CompileException( $"Two events of the sync track start at frame {start}" );
				markers.Add( (at, SyncId( source, type )) );
			}
		}
		if ( syncTracks > 1 ) context.Warning( $"The clip has {syncTracks} sync tracks, and only the first is used" );

		clip.Add( "m_events", new Kv3ArrayValue( events.OrderBy( x => x.Start ).Select( x => x.Event ) ) );

		// Each marker lasts until the next one
		markers.Sort( ( a, b ) => a.Start.CompareTo( b.Start ) );
		clip.Add( "m_syncTrack", new Kv3ObjectValue
		{
			{ "m_nStartEventOffset", 0 },
			{ "m_syncEvents", new Kv3ArrayValue( markers.Select( ( x, i ) => (Kv3Value)new Kv3ObjectValue
			{
				{ "m_ID", (ulong)x.Id },
				{ "m_startTime", x.Start },
				{ "m_duration", (i + 1 < markers.Count ? markers[i + 1].Start : 1) - x.Start },
			} ) ) },
		} );
	}

	/// <summary>The event as the engine has it, without its times. Null when it's one to leave out.</summary>
	static Kv3ObjectValue Convert( CompileContext context, Kv3Value source, string type )
	{
		if ( source.Untyped() is not Kv3ObjectValue written ) return null;
		var made = new Kv3ObjectValue( written.Members.Select( x => new Kv3Member( x.Name, x.Value ) ) );
		Set( made, "_class", type );

		// C# gets its own events' data as JSON
		if ( type == "CGenericEvent" && source.GetString( "m_name" ) == "AE_MANAGED_EVENT" )
		{
			if ( source.Get( "m_eventData" ).Get( "Data" )?.Untyped() is not Kv3ObjectValue data )
			{
				context.Warning( "A managed event has no data, so it's left out" );
				return null;
			}

			using var json = new MemoryStream();
			using ( var writer = new Utf8JsonWriter( json ) ) WriteJson( writer, data );
			if ( json.Length > MaxManagedEventSize ) throw new CompileException( $"A managed event has {json.Length} bytes of data, and can't have more than {MaxManagedEventSize}" );

			var eventData = new Kv3ObjectValue( ((Kv3ObjectValue)source.Get( "m_eventData" ).Untyped()).Members.Select( x => new Kv3Member( x.Name, x.Value ) ) );
			Set( eventData, "Data", Encoding.UTF8.GetString( json.ToArray() ) );
			Set( made, "m_eventData", eventData );
		}
		return made;
	}

	static void Set( Kv3ObjectValue data, string name, Kv3Value value )
	{
		if ( data.Members.FindLast( x => x.Name == name ) is { } member ) member.Value = value;
		else data.Add( name, value );
	}

	static void WriteJson( Utf8JsonWriter writer, Kv3Value value )
	{
		switch ( value.Untyped() )
		{
			case Kv3ObjectValue data:
				writer.WriteStartObject();
				foreach ( var member in data.Members )
				{
					writer.WritePropertyName( member.Name );
					WriteJson( writer, member.Value );
				}
				writer.WriteEndObject();
				break;
			case Kv3ArrayValue array:
				writer.WriteStartArray();
				foreach ( var item in array.Values ) WriteJson( writer, item );
				writer.WriteEndArray();
				break;
			case Kv3BooleanValue flag: writer.WriteBooleanValue( flag.Value ); break;
			case Kv3IntValue number: writer.WriteNumberValue( number.Value ); break;
			case Kv3UIntValue number: writer.WriteNumberValue( number.Value ); break;
			case Kv3DoubleValue number when double.IsFinite( number.Value ): writer.WriteNumberValue( number.Value ); break;
			case Kv3StringValue text: writer.WriteStringValue( text.Value ); break;
			case Kv3BlobValue blob: writer.WriteBase64StringValue( blob.Value ); break;
			default: writer.WriteNullValue(); break;
		}
	}

	/// <summary>What a marker made from an event is matched by between clips. 0 for events with nothing to match.</summary>
	static uint SyncId( Kv3Value source, string type )
	{
		if ( type == "CFootEvent" )
		{
			var phase = source.GetInt( "m_phase" );
			if ( phase < 0 || phase >= footPhases.Length ) throw new CompileException( $"A foot event has the phase {phase}, which isn't one" );
			return MapEntity.Hash( footPhases[phase] );
		}
		return type is "CIDEvent" or "CFloatCurveEvent" && source.GetString( "m_ID" ) is { Length: > 0 } id ? MapEntity.Hash( id ) : 0;
	}
}
