using System.Threading;

namespace Sandbox;

/// <summary>
/// One fraction for a whole game load, for the loading screen's bar. Each stage gets a share by how long it usually
/// takes, filled by the stage's own progress when it reports some and eased along by time when it doesn't, so the bar
/// keeps moving through stages that can't say how far they are.
/// </summary>
internal static class LoadProgress
{
	// Seconds a warm load usually spends in each stage. Only the proportions matter.
	static readonly Dictionary<string, double> GameLoad = new()
	{
		["start"] = 0,
		["teardown"] = 0.1,
		["reset"] = 0.6,
		["fetch"] = 0.3,
		["install"] = 1.5,
		["compile"] = 1,
		["assemblies"] = 0.5,
		["map"] = 1,
		["resources"] = 1,
		["fonts"] = 0.05,
		["scene"] = 2.5,
	};

	// A client following the host to another scene. The bar holds while it waits on the host, which says nothing of how far it is.
	static readonly Dictionary<string, double> SceneChange = new()
	{
		["start"] = 0,
		["mount"] = 0.5,
		["server"] = 0,
		["scene"] = 2.5,
	};

	const double UnknownStage = 0.3;

	// Only part of some loads: they count towards the whole once they start, so a load without them still fills the bar.
	static readonly HashSet<string> Optional = ["compile", "map"];

	// A stage eased by time gets this close to its end and waits there for the next one.
	const double TimeCap = 0.9;

	static double Sum( Dictionary<string, double> expected ) => expected.Where( x => !Optional.Contains( x.Key ) ).Sum( x => x.Value );

	static Dictionary<string, double> Expected = GameLoad;
	static double Always = Sum( GameLoad );
	static double _extra;
	static double Total => Always + _extra;

	/// <summary>
	/// A load's under way: from <see cref="Begin()"/> until it's made it, been given up on, or its loading screen's gone.
	/// </summary>
	public static bool Running { get; private set; }

	static readonly Lock _lock = new();
	static double _done;
	static string _stage;
	static RealTimeSince _since;
	static double? _reported;
	static double _reportedFrom;
	static double _shown;

	/// <summary>
	/// The last load got all the way into the game.
	/// </summary>
	public static bool Completed { get; private set; }

	public static void Complete()
	{
		Completed = true;
		Running = false;
	}

	/// <summary>
	/// The load's been given up on, or its loading screen's gone.
	/// </summary>
	public static void Stop() => Running = false;

	/// <summary>
	/// Carry on a load's bar where it was, after its loading screen was hidden for a while.
	/// </summary>
	public static void Resume() => Running = true;

	/// <summary>
	/// A new loading screen's up - the last load having made it isn't this one's, whose bar would otherwise show full
	/// until its own load begins
	/// </summary>
	public static void Forget() => Completed = false;

	static double Of( string stage ) => Expected.TryGetValue( stage, out var s ) ? s : UnknownStage;

	public static void Begin() => Begin( GameLoad );

	/// <summary>
	/// A scene change's bar, from empty - unless a load's is already going (a game's, or another scene change's), which it
	/// carries on. True if it started one, whose stages are then its to report.
	/// </summary>
	public static bool BeginSceneChange()
	{
		if ( Running ) return false;

		Begin( SceneChange );
		return true;
	}

	static void Begin( Dictionary<string, double> expected )
	{
		lock ( _lock )
		{
			Expected = expected;
			Always = Sum( expected );
			Running = true;
			_done = 0;
			_extra = 0;
			Completed = false;
			_stage = "start";
			_since = 0;
			_reported = null;
			_shown = 0;
		}
	}

	public static void Stage( string name )
	{
		lock ( _lock )
		{
			if ( _stage is not null ) _done += Of( _stage );
			if ( Optional.Contains( name ) || !Expected.ContainsKey( name ) ) _extra += Of( name );
			_stage = name;
			_since = 0;
			_reported = null;
		}
	}

	/// <summary>
	/// How far through its own work the current stage is, 0 to 1. Takes over from the time based guess from wherever
	/// that had got to, so the bar doesn't jump back.
	/// </summary>
	public static void Report( double fraction )
	{
		lock ( _lock )
		{
			if ( _reported is null ) _reportedFrom = ByTime();
			_reported = Math.Clamp( fraction, 0, 1 );
		}
	}

	static double ByTime()
	{
		var expected = Of( _stage ?? "" );
		return expected <= 0 ? 0 : TimeCap * (1 - Math.Exp( -_since / expected ));
	}

	public static double Fraction
	{
		get
		{
			lock ( _lock )
			{
				var stage = _reported is { } r ? _reportedFrom + (1 - _reportedFrom) * r : ByTime();
				var fraction = Math.Clamp( (_done + Of( _stage ?? "" ) * stage) / Total, 0, 1 );

				// Never back: a stage that runs long holds the bar, the next one moves it on.
				_shown = Math.Max( _shown, fraction );
				return _shown;
			}
		}
	}
}
