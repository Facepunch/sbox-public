using Sandbox.VR;
using static Facepunch.XR.OpenXR;

namespace Facepunch.XR;

/// <summary>
/// Which hand an input is on.
/// </summary>
internal enum InputSource
{
	LeftHand,
	RightHand,
}

/// <summary>
/// The controllers. What they read is as of the frame's start: the actions are synced as it begins. Everything reads as
/// inactive before that.
/// </summary>
internal sealed unsafe partial class XRSession
{
	// Each pose action's space on each hand, by the action's name
	readonly Dictionary<string, nint[]> poseSpaces = new();

	// Zero where the hand isn't tracked
	readonly nint[] handTrackers = new nint[2];

	XrActiveActionSet[] activeActionSets;
	bool actionsSynced;

	bool InitializeInput()
	{
		var actionSets = instance.ActionSets.ToArray();

		fixed ( nint* p = actionSets )
		{
			var info = new XrSessionActionSetsAttachInfo { countActionSets = (uint)actionSets.Length, actionSets = p };
			if ( !Check( xrAttachSessionActionSets( handle, &info ), "Failed to attach the actions" ) )
				return false;
		}

		activeActionSets = actionSets.Select( actionSet => new XrActiveActionSet { actionSet = actionSet } ).ToArray();

		foreach ( var (name, action) in instance.Actions )
		{
			if ( action.Type != XrActionType.PoseInput )
				continue;

			var spaces = new nint[2];

			for ( int hand = 0; hand < 2; hand++ )
			{
				var info = new XrActionSpaceCreateInfo { action = action.Handle, subactionPath = instance.Hands[hand] };
				nint space;

				if ( !Check( xrCreateActionSpace( handle, &info, &space ), $"Failed to create the space of {name}" ) )
					return false;

				spaces[hand] = space;
			}

			poseSpaces[name] = spaces;
		}

		if ( instance.HandTracking )
			CreateHandTrackers();

		return true;
	}

	/// <summary>
	/// Hand tracking is optional: without what it needs, it's off.
	/// </summary>
	void CreateHandTrackers()
	{
		// Real hands where there are any, else the joints the controller gives
		var dataSources = stackalloc XrHandTrackingDataSource[] { XrHandTrackingDataSource.Unobstructed, XrHandTrackingDataSource.Controller };
		var sourceInfo = new XrHandTrackingDataSourceInfoEXT { requestedDataSourceCount = 2, requestedDataSources = dataSources };

		for ( int hand = 0; hand < 2; hand++ )
		{
			var info = new XrHandTrackerCreateInfoEXT { next = &sourceInfo, hand = XrConstants.HandLeft + hand };
			nint tracker;

			if ( !Check( instance.CreateHandTracker( handle, &info, &tracker ), "Failed to create a hand tracker, hand tracking is off" ) )
			{
				Array.Clear( handTrackers );
				return;
			}

			handTrackers[hand] = tracker;
		}
	}

	void SyncActions()
	{
		fixed ( XrActiveActionSet* p = activeActionSets )
		{
			var info = new XrActionsSyncInfo { countActiveActionSets = (uint)activeActionSets.Length, activeActionSets = p };
			actionsSynced = Check( xrSyncActions( handle, &info ), "Failed to sync the actions" );
		}
	}

	bool TryGetAction( string action, InputSource hand, out XrActionStateGetInfo info )
	{
		info = new XrActionStateGetInfo();

		if ( !actionsSynced || !instance.Actions.TryGetValue( action, out var found ) )
			return false;

		info.action = found.Handle;
		info.subactionPath = instance.Hands[(int)hand];
		return true;
	}

	public (float Value, bool Active) GetFloat( InputSource hand, string action )
	{
		if ( !TryGetAction( action, hand, out var info ) )
			return default;

		var state = new XrActionStateFloat();
		return Check( xrGetActionStateFloat( handle, &info, &state ), $"Failed to read {action}" ) ? (state.currentState, state.isActive != 0) : default;
	}

	public (bool Value, bool Active) GetBool( InputSource hand, string action )
	{
		if ( !TryGetAction( action, hand, out var info ) )
			return default;

		var state = new XrActionStateBoolean();
		return Check( xrGetActionStateBoolean( handle, &info, &state ), $"Failed to read {action}" ) ? (state.currentState != 0, state.isActive != 0) : default;
	}

	public (Vector2 Value, bool Active) GetVector2( InputSource hand, string action )
	{
		if ( !TryGetAction( action, hand, out var info ) )
			return default;

		var state = new XrActionStateVector2f();
		return Check( xrGetActionStateVector2f( handle, &info, &state ), $"Failed to read {action}" )
			? (new Vector2( state.currentState.x, state.currentState.y ), state.isActive != 0)
			: default;
	}

	/// <summary>
	/// Where a hand's pose action is, or null while it isn't tracked.
	/// </summary>
	public Transform? LocatePose( InputSource hand, string action )
	{
		if ( !TryGetAction( action, hand, out var info ) || !poseSpaces.TryGetValue( action, out var spaces ) )
			return null;

		var state = new XrActionStatePose();
		if ( !Check( xrGetActionStatePose( handle, &info, &state ), $"Failed to read {action}" ) || state.isActive == 0 )
			return null;

		// Located as of the frame's predicted time. A pose the runtime can't place yet is left to the caller's last
		var location = new XrSpaceLocation();
		var result = xrLocateSpace( spaces[(int)hand], appSpace, displayTime, &location );

		const ulong validFlags = XrConstants.SpaceLocationPositionValid | XrConstants.SpaceLocationOrientationValid;
		if ( result != XrResult.Success || (location.locationFlags & validFlags) != validFlags )
			return null;

		return location.pose.GetTransform();
	}

	/// <summary>
	/// Fill <paramref name="joints"/> with a hand's joints, as it really is or wrapped around the controller. They're left as
	/// they were if the hand can't be located. <paramref name="tracked"/> is whether they come from the hand itself, not a
	/// controller.
	/// </summary>
	public void LocateHandJoints( InputSource hand, MotionRange range, Transform[] joints, out bool tracked )
	{
		tracked = false;

		var tracker = handTrackers[(int)hand];
		if ( tracker == 0 || !actionsSynced )
			return;

		var motionRange = new XrHandJointsMotionRangeInfoEXT
		{
			handJointsMotionRange = range == MotionRange.Hand ? XrHandJointsMotionRange.Unobstructed : XrHandJointsMotionRange.ConformingToController,
		};

		var locateInfo = new XrHandJointsLocateInfoEXT { next = &motionRange, baseSpace = appSpace, time = displayTime };
		var source = new XrHandTrackingDataSourceStateEXT();
		var locations = stackalloc XrHandJointLocationEXT[XrConstants.HandJointCount];
		var result = new XrHandJointLocationsEXT { next = &source, jointCount = XrConstants.HandJointCount, jointLocations = locations };

		// A hand that isn't tracked has undefined joints
		if ( instance.LocateHandJoints( tracker, &locateInfo, &result ) < 0 || result.isActive == 0 )
			return;

		tracked = source.isActive != 0 && source.dataSource == XrHandTrackingDataSource.Unobstructed;

		for ( int i = 0; i < Math.Min( joints.Length, XrConstants.HandJointCount ); i++ )
			joints[i] = locations[i].pose.GetTransform();
	}

	/// <summary>
	/// Vibrate a hand's controller. Does nothing while the session isn't focused.
	/// </summary>
	public void Vibrate( InputSource hand, float duration, float frequency, float amplitude )
	{
		if ( instance.Haptics == 0 )
			return;

		var info = new XrHapticActionInfo { action = instance.Haptics, subactionPath = instance.Hands[(int)hand] };
		var vibration = new XrHapticVibration { duration = (long)(duration * 1e9), frequency = frequency, amplitude = amplitude };
		xrApplyHapticFeedback( handle, &info, &vibration );
	}
}
