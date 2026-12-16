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
	/// The copy, a <see cref="DuplicationData"/> as JSON. Only the host and the player holding the tool have it: the
	/// host pastes from it, the player saves it. Everyone else has <see cref="CopiedPreview"/>.
	/// </summary>
	public string CopiedJson => _selection.Json;
	private readonly DupeSelection _selection = new();

	/// <summary>
	/// The copy without its objects, so every player can draw where it's being placed without being sent the
	/// whole dupe. The host sets it once it has read the copy.
	/// </summary>
	[Sync( SyncFlags.FromHost ), Change( nameof( PreviewChanged ) )]
	public string CopiedPreview { get; set; }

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

			if ( !LimitsSystem.CanSpawn( spawner ) ) return;
			Duplicate( GetPlacement( select ) );
			ShootEffects( select );
			return;
		}

		if ( Input.Pressed( "attack2" ) )
		{
			if ( !IsValidState )
			{
				Load( null );
				return;
			}

			var selectionAngle = new Transform( select.WorldPosition(), Player.EyeTransform.Rotation.Angles().WithPitch( 0 ) );
			Copy( select.GameObject, selectionAngle, Input.Down( "run" ) );

			ShootEffects( select );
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

	/// <summary>
	/// Make a dupe this tool's copy, or clear it with null. For the player holding the tool: they keep the dupe
	/// and draw it from their own copy, the host is sent it to paste from.
	/// </summary>
	public void Load( string json )
	{
		if ( IsProxy ) return;

		if ( !Networking.IsHost )
			SetFullCopy( json );

		// The host may have processed a world copy we haven't received yet.
		SendCopy( json );
	}

	[Rpc.Host]
	private void SendCopy( string json )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		SetFullCopy( json );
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

	/// <summary>
	/// Copy an object in the world and everything connected to it, or add to the copy. For the player holding the
	/// tool: the host makes the copy, keeps it to paste from and sends it back.
	/// </summary>
	public void Copy( GameObject obj, Transform selectionAngle, bool additive )
	{
		if ( IsProxy ) return;

		MakeCopy( obj, selectionAngle, additive, _selection.RequestCopy() );
	}

	[Rpc.Host]
	private void MakeCopy( GameObject obj, Transform selectionAngle, bool additive, int request )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( !additive )
			builder.Clear();

		builder.AddConnected( obj );
		builder.RemoveDeletedObjects();

		var tempDupe = DuplicationData.CreateFromObjects( builder.Objects, selectionAngle );

		var json = Json.Serialize( tempDupe );
		SetFullCopy( json, tempDupe );

		// The player holding the tool keeps the copy too, to save it
		if ( Network.Owner is { IsHost: false } )
			ReceiveCopy( json, request );

		PlayerData.For( Rpc.Caller )?.AddStat( "tool.duplicator.copy" );
	}

	// The host copied this from the world for us
	[Rpc.Owner( NetFlags.HostOnly )]
	private void ReceiveCopy( string json, int request )
	{
		if ( !Networking.IsHost )
			SetFullCopy( json, request: request );
	}

	private void SetFullCopy( string json, DuplicationData dupe = null, int? request = null )
	{
		if ( !_selection.Select( json, spawner?.Loading, request ) ) return;

		ResetCopy();
		if ( !string.IsNullOrWhiteSpace( json ) )
			SetCopy( dupe is null ? DuplicatorSpawner.FromJson( json ) : new DuplicatorSpawner( dupe, json ) );

		if ( Networking.IsHost )
			PublishPreview( spawner );
	}

	private async void PublishPreview( DuplicatorSpawner copy )
	{
		var preview = copy is null ? null : await copy.Preview;

		// Replaced or cleared while it was being read
		if ( !this.IsValid() || spawner != copy ) return;

		// Nobody draws it for a mode that isn't in use
		CopiedPreview = Enabled ? preview : null;
	}

	protected override void OnEnabled()
	{
		base.OnEnabled();

		if ( Networking.IsHost )
			PublishPreview( spawner );
	}

	protected override void OnDisabled()
	{
		base.OnDisabled();

		// Everything the toolgun syncs goes out again whenever it switches mode, so the preview only stays
		// while this is the mode. A holstered toolgun keeps its mode, and its preview.
		if ( Networking.IsHost && !Enabled )
			CopiedPreview = null;
	}

	// Refreshes of the toolgun resend the preview. Only a different one is worth reading again.
	string _drawnPreview;

	void PreviewChanged()
	{
		// The host and the player holding the tool draw the copy itself
		if ( Networking.IsHost || !IsProxy ) return;

		if ( spawner is not null && string.Equals( _drawnPreview, CopiedPreview, StringComparison.Ordinal ) )
			return;

		ResetCopy();
		_drawnPreview = CopiedPreview;
		if ( !string.IsNullOrWhiteSpace( CopiedPreview ) )
			SetCopy( DuplicatorSpawner.FromJson( CopiedPreview ) );
	}

	private void ResetCopy()
	{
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

		// After taking over as host we may still be drawing another player's preview.
		if ( CopiedJson is null || spawner is not { } currentSpawner )
			return;

		var player = Player.FindForConnection( Rpc.Caller );
		var scene = Scene;
		var owner = player.IsValid() ? player.Network.Owner : null;
		if ( !DuplicatorSpawner.IsSpawnContextValid( scene, player, owner ) ) return;

		// The host can still be reading a copy its player already has. The limits are checked once it's there, with
		// nothing to wait for between the check and the paste: requests that queued up here count one after another.
		if ( !await currentSpawner.Loading || !DuplicatorSpawner.IsSpawnContextValid( scene, player, owner ) ) return;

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
