namespace Sandbox.Audio;

/// <summary>
/// Listens for sounds in a scene.
/// </summary>
internal class Listener : IValid, IDisposable
{
	public bool IsValid => !_destroyed;

	private static readonly List<Listener> _active = [];
	private static readonly List<Listener> _removed = [];

	/// <summary>
	/// Currently active listeners.
	/// </summary>
	public static IReadOnlyList<Listener> Active => _active.AsReadOnly();

	/// <summary>
	/// Listener's that have been removed this frame.
	/// </summary>
	public static IReadOnlyList<Listener> Removed => _removed.AsReadOnly();

	/// <summary>
	/// Direct access to active listeners list. Use for iteration without allocation.
	/// </summary>
	internal static List<Listener> ActiveList => _active;

	/// <summary>
	/// Direct access to removed listeners list. Use for iteration without allocation.
	/// </summary>
	internal static List<Listener> RemovedList => _removed;

	private Transform _transform;

	/// <summary>
	/// Listener's world transform, where we are listening to sounds from.
	/// </summary>
	public Transform Transform
	{
		get
		{
			ThreadSafe.AssertIsMainThread();
			return _transform;
		}
		set
		{
			ThreadSafe.AssertIsMainThread();
			_transform = value;
		}
	}

	/// <summary>
	/// Mixer thread safe transform.
	/// </summary>
	internal Transform MixTransform { get; set; }

	/// <summary>
	/// How fast the listener moves, for the Doppler shift.
	/// </summary>
	internal VelocityTracker Motion;

	/// <summary>
	/// Listener's world position, where we are listening to sounds from.
	/// </summary>
	public Vector3 Position => Transform.Position;

	/// <summary>
	/// Weak reference to the scene, so we don't prevent GC of the scene
	/// when listeners are held in static lists.
	/// </summary>
	private readonly WeakReference<Scene> _sceneRef;

	/// <summary>
	/// Scene this listener belongs to. May return null if the scene has been collected.
	/// </summary>
	public Scene Scene => _sceneRef is not null && _sceneRef.TryGetTarget( out var scene ) ? scene : null;

	private bool _destroyed;

	public static readonly Listener Local = new();

	private Listener()
	{
	}

	public Listener( Scene scene )
	{
		_sceneRef = new WeakReference<Scene>( scene );

		_active.Add( this );
	}

	public void Dispose()
	{
		if ( _destroyed )
			return;

		// MixingThread.BuildSnapshot drains _removed; dedicated servers skip audio mixing,
		// so appending here would leak every disposed listener.
		if ( !Application.IsDedicatedServer )
			_removed.Add( this );
		_active.Remove( this );

		_destroyed = true;

		GC.SuppressFinalize( this );
	}

	~Listener()
	{
		Dispose();
	}

	public static void Clear()
	{
		_active.Clear();
		_removed.Clear();
	}
}
