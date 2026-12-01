using System.Runtime.InteropServices;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// The action manifest's actions, what fpxr's <c>Input</c> was: one action set, each action for both hands, and the
/// bindings it suggests per controller, made once for the instance (bindings can't be suggested again once a session has
/// attached them); then on each session, pose spaces per hand and hand trackers where the runtime has them.
/// </summary>
internal sealed unsafe class XrActions : IDisposable
{
	readonly XrRuntime runtime;
	XrSession session;
	XrInstanceApi Api => runtime.Api;

	ulong actionSet;
	readonly Dictionary<string, (ulong Handle, XrActionType Type)> actions = new();

	/// <summary>The hands' paths, left then right.</summary>
	readonly ulong[] hands = new ulong[2];

	/// <summary>Each pose action's space per hand.</summary>
	readonly Dictionary<string, ulong[]> poseSpaces = new();

	/// <summary>Hand trackers, left then right, when the runtime tracks hands.</summary>
	readonly ulong[] handTrackers = new ulong[2];

	/// <summary>Each hand's interaction profile, such as <c>/interaction_profiles/oculus/touch_controller</c>, or null.</summary>
	public string[] Profiles { get; } = new string[2];

	public XrActions( XrRuntime runtime, XrActionManifest manifest, Action<string> warn )
	{
		this.runtime = runtime;

		hands[0] = Api.StringToPath( XrActionManifest.LeftHand );
		hands[1] = Api.StringToPath( XrActionManifest.RightHand );

		var setInfo = new XrActionSetCreateInfo { type = XrStructureType.ActionSetCreateInfo };
		Xr.WriteString( manifest.SetName, setInfo.actionSetName, XrConst.MaxActionSetNameSize );
		Xr.WriteString( manifest.LocalizedSetName, setInfo.localizedActionSetName, XrConst.MaxLocalizedActionSetNameSize );
		ulong set = 0;
		Check( Api.xrCreateActionSet( runtime.Instance, &setInfo, &set ), "xrCreateActionSet" );
		actionSet = set;

		fixed ( ulong* subactions = hands )
		{
			foreach ( var action in manifest.Actions )
			{
				var info = new XrActionCreateInfo { type = XrStructureType.ActionCreateInfo, actionType = action.Type, countSubactionPaths = 2, subactionPaths = subactions };
				Xr.WriteString( action.Name, info.actionName, XrConst.MaxActionNameSize );
				Xr.WriteString( action.LocalizedName, info.localizedActionName, XrConst.MaxLocalizedActionNameSize );

				ulong handle = 0;
				Check( Api.xrCreateAction( actionSet, &info, &handle ), $"xrCreateAction( {action.Name} )" );
				actions[action.Name] = (handle, action.Type);
			}
		}

		foreach ( var profile in manifest.Profiles )
			Suggest( profile, warn );
	}

	/// <summary>Attach the actions to a new session, with their pose spaces and the hand trackers.</summary>
	public void Attach( XrSession session, Action<string> warn )
	{
		Detach();
		this.session = session;

		foreach ( var (name, action) in actions )
		{
			if ( action.Type != XrActionType.PoseInput ) continue;

			var spaces = new ulong[2];
			for ( var hand = 0; hand < 2; hand++ )
			{
				var info = new XrActionSpaceCreateInfo { type = XrStructureType.ActionSpaceCreateInfo, action = action.Handle, subactionPath = hands[hand], poseInActionSpace = XrPosef.Identity };
				ulong space = 0;
				Check( Api.xrCreateActionSpace( session.Handle, &info, &space ), $"xrCreateActionSpace( {name} )" );
				spaces[hand] = space;
			}

			poseSpaces[name] = spaces;
		}

		var attach = new XrSessionActionSetsAttachInfo { type = XrStructureType.SessionActionSetsAttachInfo, countActionSets = 1 };
		var sets = stackalloc ulong[1];
		sets[0] = actionSet;
		attach.actionSets = sets;
		Check( Api.xrAttachSessionActionSets( session.Handle, &attach ), "xrAttachSessionActionSets" );

		if ( runtime.SupportsHandTracking ) CreateHandTrackers( warn );
	}

	/// <summary>
	/// One controller's bindings. A runtime refuses a whole profile for one path it doesn't know: that profile is skipped
	/// with a warning, the others still bind.
	/// </summary>
	void Suggest( XrActionManifest.Profile profile, Action<string> warn )
	{
		var bindings = new List<XrActionSuggestedBinding>();
		foreach ( var binding in profile.Bindings )
		{
			if ( !actions.TryGetValue( binding.Action, out var action ) ) continue;

			try
			{
				bindings.Add( new XrActionSuggestedBinding { action = action.Handle, binding = Api.StringToPath( binding.Path ) } );
			}
			catch ( XrException e )
			{
				warn?.Invoke( $"{profile.Path}: {e.Message}" );
			}
		}

		ulong profilePath;
		try
		{
			profilePath = Api.StringToPath( profile.Path );
		}
		catch ( XrException e )
		{
			warn?.Invoke( e.Message );
			return;
		}

		var array = bindings.ToArray();
		fixed ( XrActionSuggestedBinding* p = array )
		{
			var info = new XrInteractionProfileSuggestedBinding { type = XrStructureType.InteractionProfileSuggestedBinding, interactionProfile = profilePath, countSuggestedBindings = (uint)array.Length, suggestedBindings = p };
			var result = Api.xrSuggestInteractionProfileBindings( runtime.Instance, &info );
			if ( !result.Succeeded() ) warn?.Invoke( $"The runtime refused the bindings for {profile.Path}: {result}" );
		}
	}

	void CreateHandTrackers( Action<string> warn )
	{
		for ( var hand = 0; hand < 2; hand++ )
		{
			var info = new XrHandTrackerCreateInfoEXT { type = XrStructureType.HandTrackerCreateInfoEXT, hand = hand == 0 ? XrHandEXT.Left : XrHandEXT.Right, handJointSet = 0 };
			ulong tracker = 0;
			var result = Api.xrCreateHandTrackerEXT( session.Handle, &info, &tracker );
			if ( !result.Succeeded() )
			{
				warn?.Invoke( $"xrCreateHandTrackerEXT: {result}" );
				continue;
			}

			handTrackers[hand] = tracker;
		}
	}

	/// <summary>Read the controllers' state for this frame. Nothing reads as pressed while the session isn't focused.</summary>
	public void Sync()
	{
		if ( session is null ) return;

		var active = new XrActiveActionSet { actionSet = actionSet, subactionPath = XrConst.NullPath };
		var info = new XrActionsSyncInfo { type = XrStructureType.ActionsSyncInfo, countActiveActionSets = 1, activeActionSets = &active };
		var result = Api.xrSyncActions( session.Handle, &info );
		if ( !result.Succeeded() ) VRSystem.ReportFailure( "xrSyncActions", result );
	}

	/// <summary>Find which controller each hand holds again: the runtime said it changed.</summary>
	public void UpdateProfiles()
	{
		if ( session is null ) return;

		for ( var hand = 0; hand < 2; hand++ )
		{
			var state = new XrInteractionProfileState { type = XrStructureType.InteractionProfileState };
			Profiles[hand] = Api.xrGetCurrentInteractionProfile( session.Handle, hands[hand], &state ).Succeeded()
				? Api.PathToString( state.interactionProfile )
				: null;
		}
	}

	bool Get( string name, XrActionType type, int hand, out XrActionStateGetInfo info )
	{
		info = default;
		if ( session is null || hand < 0 || !actions.TryGetValue( name, out var action ) || action.Type != type ) return false;

		info = new XrActionStateGetInfo { type = XrStructureType.ActionStateGetInfo, action = action.Handle, subactionPath = hands[hand] };
		return true;
	}

	public XrActionStateBoolean GetBoolean( string name, int hand )
	{
		var state = new XrActionStateBoolean { type = XrStructureType.ActionStateBoolean };
		if ( Get( name, XrActionType.BooleanInput, hand, out var info ) ) Api.xrGetActionStateBoolean( session.Handle, &info, &state );
		return state;
	}

	public XrActionStateFloat GetFloat( string name, int hand )
	{
		var state = new XrActionStateFloat { type = XrStructureType.ActionStateFloat };
		if ( Get( name, XrActionType.FloatInput, hand, out var info ) ) Api.xrGetActionStateFloat( session.Handle, &info, &state );
		return state;
	}

	public XrActionStateVector2f GetVector2( string name, int hand )
	{
		var state = new XrActionStateVector2f { type = XrStructureType.ActionStateVector2f };
		if ( Get( name, XrActionType.Vector2fInput, hand, out var info ) ) Api.xrGetActionStateVector2f( session.Handle, &info, &state );
		return state;
	}

	/// <summary>A pose action's pose at <paramref name="time"/>, if it's bound and tracked, and its velocity when asked.</summary>
	public bool GetPose( string name, int hand, long time, out XrPosef pose, XrSpaceVelocity* velocity = null )
	{
		pose = XrPosef.Identity;
		if ( !Get( name, XrActionType.PoseInput, hand, out var info ) ) return false;

		var state = new XrActionStatePose { type = XrStructureType.ActionStatePose };
		if ( !Api.xrGetActionStatePose( session.Handle, &info, &state ).Succeeded() || state.isActive == 0 ) return false;

		return poseSpaces.TryGetValue( name, out var spaces ) && session.Locate( spaces[hand], time, out pose, velocity );
	}

	/// <summary>Vibrate a hand's controller; a zero duration stops it, as fpxr's did.</summary>
	public void Vibrate( string name, int hand, float durationSeconds, float frequency, float amplitude )
	{
		if ( session is null || hand < 0 || !actions.TryGetValue( name, out var action ) || action.Type != XrActionType.VibrationOutput ) return;

		var info = new XrHapticActionInfo { type = XrStructureType.HapticActionInfo, action = action.Handle, subactionPath = hands[hand] };
		var vibration = new XrHapticVibration
		{
			type = XrStructureType.HapticVibration,
			duration = durationSeconds <= 0 ? XrConst.MinHapticDuration : (long)(durationSeconds * 1e9),
			frequency = frequency <= 0 ? XrConst.FrequencyUnspecified : frequency,
			amplitude = Math.Clamp( amplitude, 0, 1 ),
		};

		var result = Api.xrApplyHapticFeedback( session.Handle, &info, &vibration );
		if ( !result.Succeeded() ) VRSystem.ReportFailure( "xrApplyHapticFeedback", result );
	}

	/// <summary>
	/// A hand's joints in the play space at <paramref name="time"/>, free (<see cref="XrHandJointsMotionRangeEXT.Unobstructed"/>)
	/// or wrapped around the controller it holds. False when the runtime tracks no hand there.
	/// </summary>
	public bool LocateHand( int hand, XrHandJointsMotionRangeEXT range, long time, Span<XrHandJointLocationEXT> joints )
	{
		if ( session is null || hand < 0 || handTrackers[hand] == 0 || time == 0 || joints.Length < XrConst.HandJointCount ) return false;

		var motionRange = new XrHandJointsMotionRangeInfoEXT { type = XrStructureType.HandJointsMotionRangeInfoEXT, handJointsMotionRange = range };
		var info = new XrHandJointsLocateInfoEXT
		{
			type = XrStructureType.HandJointsLocateInfoEXT,
			next = runtime.SupportsMotionRange ? &motionRange : null,
			baseSpace = session.Space,
			time = time,
		};

		fixed ( XrHandJointLocationEXT* p = joints )
		{
			var locations = new XrHandJointLocationsEXT { type = XrStructureType.HandJointLocationsEXT, jointCount = XrConst.HandJointCount, jointLocations = p };
			if ( !Api.xrLocateHandJointsEXT( handTrackers[hand], &info, &locations ).Succeeded() ) return false;
			return locations.isActive != 0;
		}
	}

	static void Check( XrResult result, string call )
	{
		if ( !result.Succeeded() ) throw new XrException( call, result );
	}

	/// <summary>Let go of what the session's actions were attached with, before the session goes.</summary>
	public void Detach()
	{
		if ( session is null ) return;

		for ( var hand = 0; hand < 2; hand++ )
		{
			if ( handTrackers[hand] != 0 ) Api.xrDestroyHandTrackerEXT( handTrackers[hand] );
			handTrackers[hand] = 0;
		}

		foreach ( var spaces in poseSpaces.Values )
			foreach ( var space in spaces ) if ( space != 0 ) Api.xrDestroySpace( space );
		poseSpaces.Clear();

		Profiles[0] = Profiles[1] = null;
		session = null;
	}

	public void Dispose()
	{
		Detach();

		// Destroying the set destroys its actions
		if ( actionSet != 0 ) Api.xrDestroyActionSet( actionSet );
		actionSet = 0;
		actions.Clear();
	}
}
