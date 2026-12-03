using System;

public class GridScene : Component, IBenchmarkComponent
{
	[Property] public string TestName { get; set; }
	[Property] public float Duration { get; set; } = 5.0f;

	[Property] public int Size { get; set; } = 10;

	[Property] public int Spacing { get; set; } = 128;

	[Property] public GameObject Prefab { get; set; }

	[Property] public bool DoZAxis { get; set; } = true;

	[Property] public bool StaticCamera { get; set; } = false;

	// Defer sampling until (nearly) all spawned rigidbodies have gone to sleep. For "settled physics"
	// scenes (e.g. physics.events.sleeping) the bodies fall and collide for the first second+, then
	// sleep — sampling before that catches the chaotic fall/settle churn and the awake->asleep
	// transition mid-window, which makes the per-run frame time bimodal. Waiting for sleep makes the
	// scene measure the stable settled state instead.
	[Property] public bool WaitForSleep { get; set; } = false;

	// Number of complete camera revolutions performed across the measured window. Whole loops keep
	// the averaged result independent of where a run happens to start and of the window length.
	[Property] public int OrbitLoops { get; set; } = 1;

	// Sample-window timing, set from OnBeginSample so the orbit is anchored to the measured window
	// (TimeSince resets at sampling start) rather than raw global Time.Now. Driving it off Time.Now
	// meant every run's window landed on a different, random arc of the orbit, which for view-dependent
	// scenes (shadows, lots of on-screen objects) was a large source of run-to-run variance.
	bool _sampling;
	bool _standalonePreview;
	TimeSince _sinceSampleStart;
	float _sampleDuration;

	protected override void OnEnabled()
	{
		_standalonePreview = !Scene.GetAllComponents<BenchmarkRunner>().Any();
		if ( _standalonePreview )
		{
			((IBenchmarkComponent)this).Start();

		}
	}

	protected override void OnUpdate()
	{
		if ( StaticCamera )
		{
			Scene.Camera.WorldPosition = Vector3.Zero;
			Scene.Camera.WorldRotation = Rotation.Identity;
			return;
		}

		// Hold at the first sampled pose during warm-up so beginning the orbit doesn't cut the view.
		float angle = 0f;
		if ( _sampling && _sampleDuration > 0f )
		{
			// Inside the measured window: drive the orbit from sample-local time so every run traces
			// the identical OrbitLoops-revolution path -> deterministic and phase/duration-invariant.
			angle = MathF.Tau * OrbitLoops * ((float)_sinceSampleStart / _sampleDuration);
		}
		else if ( _standalonePreview )
		{
			const float speed = 0.5f;
			angle = Time.Now * speed;
		}

		var distance = Spacing * Size * (DoZAxis ? 0.75f : 0.6f);
		Scene.Camera.WorldPosition = new Vector3( MathF.Sin( angle ) * distance, MathF.Cos( angle ) * distance, distance );
		Scene.Camera.WorldRotation = Rotation.LookAt( -Scene.Camera.WorldPosition );
	}

	string IBenchmarkComponent.Name => TestName;
	float IBenchmarkComponent.Duration => Duration;

	void IBenchmarkComponent.OnBeginSample( float duration )
	{
		_sampleDuration = duration > 0f ? duration : Duration;
		_sinceSampleStart = 0;
		_sampling = true;
	}

	List<Rigidbody> _sleepBodies;

	bool IBenchmarkComponent.IsReady()
	{
		if ( !WaitForSleep )
			return true;

		// Cache the spawned rigidbodies once, then poll: ready when >=99% are asleep.
		_sleepBodies ??= created.Select( go => go.Components.Get<Rigidbody>() ).Where( r => r is not null ).ToList();
		if ( _sleepBodies.Count == 0 )
			return true;

		int awakeAllowed = (int)(_sleepBodies.Count * 0.01f);
		int awake = 0;
		foreach ( var b in _sleepBodies )
		{
			if ( !b.Sleeping && ++awake > awakeAllowed )
				return false;
		}
		return true;
	}

	List<GameObject> created = new();

	void IBenchmarkComponent.Start()
	{
		if ( Prefab is null )
			return;

		var halfDistance = Size * Spacing * 0.5f;

		if ( DoZAxis )
		{
			for ( int x = 0; x < Size; x++ )
			{
				for ( int y = 0; y < Size; y++ )
				{
					for ( int z = 0; z < Size; z++ )
					{
						GameObject instance = CloneTemplate( new Vector3( x * Spacing, y * Spacing, z * Spacing ) - halfDistance );
						created.Add( instance );
					}
				}
			}
		}
		else
		{
			for ( int x = 0; x < Size; x++ )
				for ( int y = 0; y < Size; y++ )
				{
					GameObject instance = CloneTemplate( new Vector3( x * Spacing - halfDistance, y * Spacing - halfDistance, 0 ) );
					created.Add( instance );
				}
		}

	}

	GameObject CloneTemplate( Vector3 position )
	{
		if ( Prefab.Components.Get<AnimationModulator>() is not { Clothing: true } )
			return Prefab.Clone( position );

		// The live template is already dressed. Reset the cloned body before its
		// dresser starts and records the bodygroups to use under other outfits.
		var instance = Prefab.Clone( new Transform( position ), startEnabled: false );
		var body = instance.Components.Get<SkinnedModelRenderer>( FindMode.EverythingInSelf );
		body.BodyGroups = body.Model.Parts.DefaultMask;
		instance.Enabled = true;
		return instance;
	}

	void IBenchmarkComponent.End()
	{
		_sampling = false;

		foreach ( var o in created )
		{
			o.Destroy();
		}
	}
}
