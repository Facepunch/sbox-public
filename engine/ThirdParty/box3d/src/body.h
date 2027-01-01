// SPDX-FileCopyrightText: 2025 Erin Catto
// SPDX-License-Identifier: MIT

#pragma once

#include "physics_world.h"

#include "box3d/constants.h"
#include "box3d/math_functions.h"
#include "box3d/types.h"

typedef struct b3World b3World;

enum b3BodyFlags
{
	b3_fixedRotation = 0x00000001,

	// This flag is used for debug draw and contact recycling. Only lives on b3BodySim.
	b3_isFast = 0x00000002,

	// This dynamic body does a final CCD pass against all body types, but not other bullets
	b3_isBullet = 0x00000004,

	// This body was speed capped in the current time step
	b3_isSpeedCapped = 0x00000008,

	// This body had a time of impact event in the current time step (body sim only)
	b3_hadTimeOfImpact = 0x00000010,

	// This body has no limit on angular velocity
	b3_allowFastRotation = 0x00000020,

	// This bullet body needs to have its AABB increased. Needed because bullets don't follow
	// the standard broad-phase update.
	b3_enlargeBulletBounds = 0x00000040,

	// This body is dynamic so the solver should write to it.
	// This prevents writing to kinematic bodies that causes a multithreaded sharing
	// cache coherence problem even when the values are not changing.
	// Used for b3BodyState flags.
	b3_dynamicFlag = 0x00000080,

	b3_enableSleep = 0x00000100,

	b3_enableContactRecycling = 0x00000200,

	// The user deferred mass computation via the updateBodyMass shape option and mass
	// data still hasn't been set.
	b3_dirtyMass = 0x00000400,

	b3_enableGyroscopicTorque = 0x00000800,

#ifdef SBOX
	// PhysicsBodySettings.MotionLocks, in world space. Unlike a motion lock joint these
	// apply to the center of mass and can restrict any combination of rotation axes.
	b3_lockShift = 24,
	b3_lockLinearX = 1 << b3_lockShift,
	b3_lockLinearY = 2 << b3_lockShift,
	b3_lockLinearZ = 4 << b3_lockShift,
	b3_lockAngularY = 8 << b3_lockShift,
	b3_lockAngularZ = 16 << b3_lockShift,
	b3_lockAngularX = 32 << b3_lockShift,
	b3_fixedTranslation = b3_lockLinearX | b3_lockLinearY | b3_lockLinearZ,
	b3_allAngularLocks = b3_lockAngularX | b3_lockAngularY | b3_lockAngularZ,
	b3_allLocks = b3_fixedTranslation | b3_allAngularLocks,
#endif

	// These flags are transient per time step. These may be different across b3Body, b3BodySim, and b3BodyState.
	b3_bodyTransientFlags = b3_isSpeedCapped | b3_hadTimeOfImpact,
};

#ifdef SBOX
static inline b3Vec3 b3LockLinearVelocity( b3Vec3 v, uint32_t flags )
{
	v.x = ( flags & b3_lockLinearX ) ? 0.0f : v.x;
	v.y = ( flags & b3_lockLinearY ) ? 0.0f : v.y;
	v.z = ( flags & b3_lockLinearZ ) ? 0.0f : v.z;
	return v;
}

static inline b3Vec3 b3LockAngularVelocity( b3Vec3 w, uint32_t flags )
{
	w.x = ( flags & b3_lockAngularX ) ? 0.0f : w.x;
	w.y = ( flags & b3_lockAngularY ) ? 0.0f : w.y;
	w.z = ( flags & b3_lockAngularZ ) ? 0.0f : w.z;
	return w;
}
#endif

// Body organizational details that are not used in the solver.
typedef struct b3Body
{
	void* userData;

	// index of solver set stored in b3World
	// may be B3_NULL_INDEX
	int setIndex;

	// body sim and state index within set
	// may be B3_NULL_INDEX
	int localIndex;

	// [31 : contactId | 1 : edgeIndex]
	int headContactKey;
	int contactCount;

	// todo maybe move this to the body sim
	int headShapeId;
	int shapeCount;

	int headChainId;

	// [31 : jointId | 1 : edgeIndex]
	int headJointKey;
	int jointCount;

	// All enabled dynamic and kinematic bodies are in an island.
	int islandId;

	// Index into the island's bodies array for O(1) swap-removal.
	// B3_NULL_INDEX when not in an island.
	int islandIndex;

	float sleepThreshold;
	float sleepTime;
	float sleepVelocity;
	float safetyFactor;
	float mass;

	// this is used to adjust the fellAsleep flag in the body move array
	int bodyMoveIndex;

	int id;

	// b3BodyFlags
	uint32_t flags;
	uint32_t nameId;

	b3BodyType type;

	// This is monotonically advanced when a body is allocated in this slot
	// Used to check for invalid b3BodyId
	uint16_t generation;
} b3Body;

// Body State
// The body state is designed for fast conversion to and from SIMD via scatter-gather.
// Only awake dynamic and kinematic bodies have a body state.
// This is used in the performance critical constraint solver
//
// The solver operates on the body state. The body state array does not hold static bodies. Static bodies are shared
// across worker threads. It would be okay to read their states, but writing to them would cause cache thrashing across
// workers, even if the values don't change.
// This causes some trouble when computing anchors. I rotate joint anchors using the body rotation every sub-step. For static
// bodies the anchor doesn't rotate. Body A or B could be static and this can lead to lots of branching. This branching
// should be minimized.
//
// Solution 1:
// Use delta rotations. This means anchors need to be prepared in world space. The delta rotation for static bodies will be
// identity using a dummy state. Base separation and angles need to be computed. Manifolds will be behind a frame, but that
// is probably best if bodies move fast.
//
// Solution 2:
// Use full rotation. The anchors for static bodies will be in world space while the anchors for dynamic bodies will be in local
// space. Potentially confusing and bug prone.
//
// Note:
// I rotate joint anchors each sub-step but not contact anchors. Joint stability improves a lot by rotating joint anchors
// according to substep progress. Contacts have reduced stability when anchors are rotated during substeps, especially for
// round shapes.
//
// 64 bytes
typedef struct b3BodyState
{
	b3Vec3 linearVelocity; // 12
	float padding1;

	b3Vec3 angularVelocity; // 12
	float padding2;

	// Using delta position reduces round-off error far from the origin
	b3Vec3 deltaPosition; // 12

	// b3BodyFlags
	// Important flags: locking, dynamic
	uint32_t flags; // 4

	// Using delta rotation because I cannot access the full rotation on static bodies in
	// the solver and must use zero delta rotation for static bodies (c,s) = (1,0)
	b3Quat deltaRotation; // 16
} b3BodyState;

// Identity body state, notice the deltaRotation is identity
static const b3BodyState b3_identityBodyState = {
	{ 0.0f, 0.0f, 0.0f }, 0.0f, { 0.0f, 0.0f, 0.0f }, 0.0f, { 0.0f, 0.0f, 0.0f }, 0, { { 0.0f, 0.0f, 0.0f }, 1.0f },
};

// Body simulation data used for integration of position and velocity
// Transform data used for collision and solver preparation.
typedef struct b3BodySim
{
	// transform for body origin, double translation in large world mode
	b3WorldTransform transform;

	// center of mass position in world space
	b3Pos center;

	// b3BodyFlags
	uint32_t flags;

	float minExtent;
	b3Vec3 maxExtent;

	// previous rotation and COM for TOI
	b3Quat rotation0;
	b3Pos center0;

	// location of center of mass relative to the body origin
	b3Vec3 localCenter;

	b3Vec3 force;
	b3Vec3 torque;

	float invMass;

	// Local space inertia
	b3Matrix3 inertia;

	// Rotational inertia about the center of mass. The world space inverse inertia tensor
	// must be updated whenever the body rotation is modified.
	b3Matrix3 invInertiaLocal;
	b3Matrix3 invInertiaWorld;

	float linearDamping;
	float angularDamping;
	float gravityScale;

	// Index of b3Body
	int bodyId;
} b3BodySim;

// Get a validated body from a world using an id.
b3Body* b3GetBodyFullId( b3World* world, b3BodyId bodyId );

b3WorldTransform b3GetBodyTransformQuick( b3World* world, b3Body* body );
b3WorldTransform b3GetBodyTransform( b3World* world, int bodyId );

// Create a b3BodyId from a raw id.
b3BodyId b3MakeBodyId( b3World* world, int bodyId );

bool b3ShouldBodiesCollide( b3World* world, b3Body* bodyA, b3Body* bodyB );
bool b3IsBodyAwake( b3World* world, b3Body* body );

b3BodySim* b3GetBodySim( b3World* world, b3Body* body );
b3BodyState* b3GetBodyState( b3World* world, b3Body* body );

// careful calling this because it can invalidate body, state, joint, and contact pointers
bool b3WakeBody( b3World* world, b3Body* body );
bool b3WakeBodyWithLock( b3World* world, b3Body* body );

void b3UpdateBodyMassData( b3World* world, b3Body* body );
void b3SyncBodyFlags( b3World* world, b3Body* body );
void b3RefreshBodyContactIndices( b3World* world, b3Body* body );

// Encode the body sim index for storage in the contact.
static inline int b3EncodeBodySimIndex( const b3Body* body )
{
	if ( body->setIndex == b3_awakeSet )
	{
		return body->localIndex;
	}

	if ( body->setIndex == b3_staticSet )
	{
		return -( body->localIndex + 2 );
	}

	return B3_NULL_INDEX;
}

static inline bool b3IsStaticSimIndex( int encodedBodySimIndex )
{
	return encodedBodySimIndex < B3_NULL_INDEX;
}

static inline int b3DecodeAwakeIndex( int encodedBodySimIndex )
{
	return encodedBodySimIndex >= 0 ? encodedBodySimIndex : B3_NULL_INDEX;
}

static inline int b3SleepBodySimIndex( int encodedBodySimIndex )
{
	return encodedBodySimIndex >= 0 ? B3_NULL_INDEX : encodedBodySimIndex;
}

// Make a sweep relative to a base position to keep TOI in float precision far from the origin.
static inline b3Sweep b3MakeRelativeSweep( const b3BodySim* bodySim, b3Pos base )
{
	b3Sweep s;
	s.c1 = b3SubPos( bodySim->center0, base );
	s.c2 = b3SubPos( bodySim->center, base );
	s.q1 = bodySim->rotation0;
	s.q2 = bodySim->transform.q;
	s.localCenter = bodySim->localCenter;
	return s;
}
