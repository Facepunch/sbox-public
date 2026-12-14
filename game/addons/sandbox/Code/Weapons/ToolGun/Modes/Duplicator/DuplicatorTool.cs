using Sandbox.UI;
using System.Text.Json;
using System.Text.Json.Nodes;

[Icon( "content_copy" )]
[Title( "#tool.name.duplicator" )]
[ClassName( "duplicator" )]
[Group( "#tool.group.building" )]
public sealed partial class DuplicatorTool : ToolMode
{
	/// <summary>
	/// When we right click, to "copy" something, we create a Duplication object
	/// and serialize it to Json and store it here.
	/// </summary>
	[Sync( SyncFlags.FromHost ), Change( nameof( JsonChanged ) )]
	public string CopiedJson { get; set; }

	/// <summary>
	/// Breaks ties between identical local saves in favor of the entry last loaded or saved.
	/// </summary>
	internal string PreferredDupeId { get; private set; }

	DuplicatorSpawner spawner;
	LinkedGameObjectBuilder builder = new() { RejectPlayers = true };

	Rotation _rotationOffset = Rotation.Identity;
	Rotation _spinRotation = Rotation.Identity;
	Rotation _snapRotation = Rotation.Identity;
	bool _isSnapping;
	bool _isRotating;

	/// <summary>
	/// While held, the duplication's up axis follows the surface normal instead of world up
	/// </summary>
	[Sync] public bool AlignToSurface { get; set; }

	public override string Description => "#tool.hint.duplicator.description";
	public override string PrimaryAction => spawner is not null ? "#tool.hint.duplicator.place" : null;
	public override string SecondaryAction => "#tool.hint.duplicator.copy";

	/// <summary>
	/// Shows the rotation hint while a duplication is available to place.
	/// </summary>
	public override string ReloadAction => spawner is not null ? "#tool.hint.duplicator.rotate" : null;

	public override string SnapAction => spawner is not null ? "#tool.hint.duplicator.align" : null;

	public override void OnCameraMove( Player player, ref Angles angles )
	{
		base.OnCameraMove( player, ref angles );

		if ( _isRotating )
			angles = default;
	}

	const string CopySound = "weapons/toolgun/sounds/toolgun.mode.duplicator.copy.sound";
	const string PasteSound = "weapons/toolgun/sounds/toolgun.mode.duplicator.paste.sound";

	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	void PlayCopySound() => Toolgun?.PlayModeSound( CopySound );

	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	void PlayPasteSound() => Toolgun?.PlayModeSound( PasteSound );

	/// <summary>
	/// Handles copying, placing, and rotating the duplication while reload is held.
	/// </summary>
	public override void OnControl()
	{
		base.OnControl();

		_isRotating = spawner is not null && Input.Down( "reload" );
		Toolgun.SetIsUsingJoystick( _isRotating );

		var isSnapping = Input.Down( "run" );
		if ( !isSnapping && _isSnapping ) _spinRotation = _snapRotation;
		_isSnapping = isSnapping;

		if ( _isRotating )
		{
			var look = Toolgun.ToolLook with { pitch = 0 };

			if ( _isSnapping )
			{
				if ( MathF.Abs( look.yaw ) > MathF.Abs( look.pitch ) ) look.pitch = 0;
				else look.yaw = 0;
			}

			_spinRotation = Rotation.From( look ) * _spinRotation;
			Input.Clear( "reload" );

			if ( _isSnapping )
			{
				var snapped = _spinRotation.Angles();
				_rotationOffset = snapped.SnapToGrid( 45f );
			}
			else
			{
				_rotationOffset = _spinRotation;
			}

			_snapRotation = _rotationOffset;

			Toolgun.UpdateJoystick( new Angles( look.yaw, look.pitch, 0 ) );
		}

		AlignToSurface = Input.Down( "snap" );

		var select = TraceSelect();
		IsValidState = IsValidTarget( select );

		if ( spawner is { IsReady: true } && Input.Pressed( "attack1" ) )
		{
			if ( !IsValidPlacementTarget( select ) )
			{
				// make invalid noise
				return;
			}

			Duplicate( GetPlacement( select ) );
			ShootEffects( select );
			PlayPasteSound();
			return;
		}

		if ( Input.Pressed( "attack2" ) )
		{
			if ( !IsValidState )
			{
				CopiedJson = default;
				return;
			}

			var selectionAngle = new Transform( select.WorldPosition(), Player.EyeTransform.Rotation.Angles().WithPitch( 0 ) );
			Copy( select.GameObject, selectionAngle, Input.Down( "run" ) );

			ShootEffects( select );
			PlayCopySound();
		}
	}

	/// <summary>
	/// Save the current dupe to storage.
	/// </summary>
	public void Save()
	{
		string data = CopiedJson;
		var packages = Cloud.ResolvePrimaryAssetsFromJson( data );

		var storage = Storage.CreateEntry( "dupe" );
		storage.SetMeta( "packages", packages.Select( x => x.FullIdent ) );
		storage.Files.WriteAllText( "/dupe.json", data );

		using var bitmap = SandboxWorkshop.CreatePreview();
		RenderIconToBitmap( data, bitmap );

		storage.SetThumbnail( bitmap );
		PreferredDupeId = storage.Id;
	}

	[Rpc.Host]
	public void Load( string json )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		CopiedJson = json;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();

		if ( Application.IsDedicatedServer )
			return;

		// this is called on every client, so we can see what the other
		// players are placing. It's kind of cool.
		DrawPreview();
	}

	[Rpc.Host]
	public void Copy( GameObject obj, Transform selectionAngle, bool additive )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( !additive )
			builder.Clear();

		builder.AddConnected( obj );
		builder.RemoveDeletedObjects();

		var tempDupe = DuplicationData.CreateFromObjects( builder.Objects, selectionAngle );

		var json = Json.Serialize( tempDupe );
		PublishLocalCopy( tempDupe, json );

		PlayerData.For( Rpc.Caller )?.AddStat( "tool.duplicator.copy" );
	}

	// Refreshes of the toolgun resend the copy. Parsing it again is the expensive part, so only on a different one.
	string _parsedJson;

	void JsonChanged()
	{
		if ( spawner is not null && string.Equals( _parsedJson, CopiedJson, StringComparison.Ordinal ) )
			return;

		ResetCopy( CopiedJson );
		if ( !string.IsNullOrWhiteSpace( CopiedJson ) )
			SetCopy( DuplicatorSpawner.FromJson( CopiedJson ) );
	}

	private void PublishLocalCopy( DuplicationData dupe, string json )
	{
		// The host just built this snapshot. The synced JSON is still needed by clients and storage.
		if ( spawner is null || !string.Equals( _parsedJson, json, StringComparison.Ordinal ) )
		{
			ResetCopy( json );
			SetCopy( new DuplicatorSpawner( dupe, json ) );
		}

		CopiedJson = json;
	}

	private void ResetCopy( string json )
	{
		_parsedJson = json;
		spawner = null;
		_rotationOffset = Rotation.Identity;
		_spinRotation = Rotation.Identity;
		_snapRotation = Rotation.Identity;
	}

	private void SetCopy( DuplicatorSpawner value )
	{
		spawner = value;
		if ( Player?.IsLocalPlayer == true ) CloudLoadTracker.Track( spawner.Loading );
	}

	void DrawPreview()
	{
		if ( spawner is null ) return;

		var select = TraceSelect();
		if ( !IsValidPlacementTarget( select ) ) return;

		var overlayMaterial = IsProxy ? Material.Load( "materials/effects/duplicator_override_other.vmat" ) : Material.Load( "materials/effects/duplicator_override.vmat" );
		spawner.DrawPreview( GetPlacement( select ), overlayMaterial );
	}

	Transform GetPlacement( SelectionPoint select )
	{
		var eyeRotation = Player.EyeTransform.Rotation;
		var up = AlignToSurface ? select.WorldTransform().Rotation.Forward : Vector3.Up;

		// Face the view direction projected onto the surface, falling back to view up when looking straight at it.
		var forward = eyeRotation.Forward - up * Vector3.Dot( eyeRotation.Forward, up );
		if ( forward.LengthSquared < 0.01f )
			forward = eyeRotation.Up - up * Vector3.Dot( eyeRotation.Up, up );

		var rotation = Rotation.LookAt( forward.Normal, up ) * _rotationOffset;
		var position = select.WorldPosition() - up * spawner.Bounds.Mins.z;

		return new Transform( position, rotation );
	}


	bool IsValidTarget( SelectionPoint source )
	{
		if ( !source.IsValid() ) return false;
		if ( source.IsWorld ) return false;
		if ( source.IsPlayer ) return false;

		return true;
	}

	bool IsValidPlacementTarget( SelectionPoint source )
	{
		if ( !source.IsValid() ) return false;

		return true;
	}

	[Rpc.Host]
	public async void Duplicate( Transform dest )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( spawner is not { } currentSpawner )
			return;

		var player = Player.FindForConnection( Rpc.Caller );
		var scene = Scene;
		var owner = player.IsValid() ? player.Network.Owner : null;
		if ( !DuplicatorSpawner.IsSpawnContextValid( scene, player, owner ) ) return;

		var spawnData = new Global.ISpawnEvents.SpawnData
		{
			Spawner = currentSpawner,
			Transform = dest,
			Player = owner
		};

		using ( currentSpawner.InspectSerializedObjects() )
		{
			scene.RunEvent<Global.ISpawnEvents>( x => x.OnSpawn( spawnData ) );
		}

		if ( spawnData.Cancelled || !DuplicatorSpawner.IsSpawnContextValid( scene, player, owner ) )
			return;

		var objects = await currentSpawner.Spawn( dest, player );
		if ( !DuplicatorSpawner.IsSpawnContextValid( scene, player, owner ) ) return;

		if ( objects is { Count: > 0 } )
		{
			var undo = player.Undo.Create();
			undo.Name = "#tool.undo.duplication";
			undo.Add( objects );

			scene.RunEvent<Global.ISpawnEvents>( x => x.OnPostSpawn( new Global.ISpawnEvents.PostSpawnData
			{
				Spawner = currentSpawner,
				Transform = dest,
				Player = owner,
				Objects = objects
			} ) );

			player.PlayerData?.AddStat( "tool.duplicator.spawn" );
		}
	}

	public static void FromStorage( Storage.Entry item )
	{
		var localPlayer = Player.FindLocalPlayer();
		if ( localPlayer == null ) return;

		var inventory = localPlayer.GetComponent<PlayerInventory>();
		if ( !inventory.IsValid() ) return;

		inventory.SetToolMode( "DuplicatorTool" );

		var toolmode = localPlayer.GetComponentInChildren<DuplicatorTool>( true );

		// we don't have a duplicator tool!
		if ( toolmode is null ) return;

		var json = item.Files.ReadAllText( "/dupe.json" );
		toolmode.PreferredDupeId = item.Id;
		toolmode.Load( json );
	}

	public static async Task FromWorkshop( Storage.QueryItem item )
	{
		var notice = Notices.AddNotice( "downloading", Color.Yellow, Game.Language.GetPhrase( "tool.duplicator.installing", new() { { "name", item.Title } } ), 0 );
		notice?.AddClass( "progress" );

		var installed = await item.Install();

		notice?.Dismiss();

		if ( installed == null ) return;

		FromStorage( installed );
	}
}
