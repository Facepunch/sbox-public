using System.Threading;

namespace Sandbox.Services;

/// <summary>
/// Allows access to stats for the current game. Stats are defined by the game's author
/// and can be used to track anything from player actions to performance metrics. They are
/// how you submit data to leaderboards.
/// </summary>
public static partial class Stats
{
	/// <summary>
	/// Send any pending stats to the backend. Don't wait for confirmation of ingestiom, fire and forget.
	/// </summary>
	public static Task FlushAsync( CancellationToken token = default ) => Api.Stats.FlushAsync( token );

	/// <summary>
	/// Send any pending stats to the backend. Don't wait for confirmation of ingestiom, fire and forget.
	/// </summary>
	public static void Flush() => _ = Api.Stats.FlushAsync( default );

	/// <summary>
	/// Send any pending stats to the backend, will wait until they're available for query before finishing.
	/// </summary>
	public static Task FlushAndWaitAsync( CancellationToken token = default ) => Api.Stats.FlushAsync( token );

	public static void Increment( string name, double amount ) => Increment( name, amount, data: null );

	[Obsolete]
	public static void Increment( string name, double amount, string context, object data = default ) => Increment( name, amount );

	public static void Increment( string name, double amount, Dictionary<string, object> data )
	{
		var gameId = Application.GameId;
		if ( gameId == 0 ) return;

		Api.Stats.AddIncrement( gameId, name, amount, GetObjectDictionary( data ) );
		GetLocalPlayerStats( gameId ).Predict( name, amount );
	}

	internal static Dictionary<string, object> GetObjectDictionary( object data )
	{
		if ( data is null )
			return null;

		// Snapshot now, in the caller's context. The pending queue can be serialized later from the menu
		try
		{
			var json = System.Text.Json.JsonSerializer.Serialize( data );
			return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>( json );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Couldn't encode stat data ({e.Message})" );
			return null;
		}
	}

	public static void SetValue( string name, double amount, string context = null, object data = null )
	{
		var gameId = Application.GameId;
		if ( gameId == 0 ) return;

		Api.Stats.SetValue( gameId, name, amount, GetObjectDictionary( data ) );
		GetLocalPlayerStats( gameId ).Predict( name, amount );
	}

	public static void SetValue( string name, double amount, Dictionary<string, object> data )
	{
		var gameId = Application.GameId;
		if ( gameId == 0 ) return;

		Api.Stats.SetValue( gameId, name, amount, GetObjectDictionary( data ) );
		GetLocalPlayerStats( gameId ).Predict( name, amount );
	}
}

