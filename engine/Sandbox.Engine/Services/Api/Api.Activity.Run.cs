namespace Sandbox;

internal static partial class Api
{
	public static partial class Activity
	{
		/// <summary>One application run. Times are monotonic seconds since startup.</summary>
		internal sealed class GameplayRun
		{
			readonly HashSet<string> games = new( StringComparer.OrdinalIgnoreCase );
			double? playingSince;
			bool qualified;

			public string FirstGame { get; private set; }
			public double? FirstGameAt { get; private set; }
			public int GameCount => games.Count;
			public double PlaySeconds { get; private set; }

			public void Reset()
			{
				games.Clear();
				playingSince = FirstGameAt = null;
				FirstGame = null;
				PlaySeconds = 0;
				qualified = false;
			}

			/// <summary>Returns true only on the first transition to gameplay.</summary>
			public bool Change( string game, double now )
			{
				if ( playingSince is { } start ) PlaySeconds += now - start;
				playingSince = null;
				if ( string.IsNullOrWhiteSpace( game ) ) return false;

				game = game.Split( '#' )[0].Trim();
				if ( game.Length == 0 ) return false;
				playingSince = now;
				games.Add( game );
				if ( FirstGame is not null ) return false;
				FirstGame = game;
				FirstGameAt = now;
				return true;
			}

			public bool ReachedFiveMinutes( double now )
			{
				if ( qualified || PlaySeconds + (now - (playingSince ?? now)) < 300 ) return false;
				qualified = true;
				return true;
			}
		}
	}
}
