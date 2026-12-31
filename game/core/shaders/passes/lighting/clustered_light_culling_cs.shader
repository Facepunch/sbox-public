// clustered_light_culling_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Clustered light culling compute shader.";

#include "sbox/pass.slangh"

Mode( Default );

#define CLUSTERED_LIGHT_CULLING_CS

#include "sbox/system.slangh"
#include "sbox/shading.slangh"
#include "sbox/classes.slangh"
#include "sbox/classes/decals.slangh"

// Each group stages a batch for 4x4x4 clusters. Walking the candidate mask from the lowest bit keeps light indices
// sorted for the pixel shader's scalarized loop.
#define GROUP_SIZE_X 4
#define GROUP_SIZE_Y 4
#define GROUP_SIZE_Z 4
#define GROUP_SIZE ( GROUP_SIZE_X * GROUP_SIZE_Y * GROUP_SIZE_Z ) // two mask words, see PublishCandidates

groupshared float4 SharedSphere[GROUP_SIZE]; // bounding sphere in cluster space, w = radius
groupshared float4 SharedApex[GROUP_SIZE];   // spot apex in cluster space, w = range
groupshared float4 SharedAxis[GROUP_SIZE];   // spot axis in cluster space, w = outer cone cosine, 0 for everything in front, below -1 for no cone
groupshared uint SharedFeatures[GROUP_SIZE]; // ClusterFeature bits the light adds to every cluster it reaches
groupshared uint SharedMask[2][2];           // survivors, double-buffered by batch parity
groupshared float4 SharedEnvMap[5][GROUP_SIZE]; // an envmap's EnvMapBounds (Store, Staged)

// Cluster space is an orthonormal camera basis with x right, y up and z forward. Its axis-aligned cluster boxes allow
// an exact sphere-box test at corners.
struct ClusterSpace
{
    float3 Right;
    float3 Up;
    float3 Forward;
    bool Ortho;

    static ClusterSpace Create()
    {
        ClusterSpace space;
        space.Forward = normalize( g_vCameraDirWs.xyz );
        space.Up = normalize( g_vCameraUpDirWs.xyz - space.Forward * dot( g_vCameraUpDirWs.xyz, space.Forward ) );
        space.Right = cross( space.Forward, space.Up );
        // Same test as Cluster::Query: an ortho projection keeps w = 1
        space.Ortho = g_matViewToProjection[3].w != 0;
        return space;
    }

    float3 ToSpace( float3 vectorWs ) { return float3( dot( vectorWs, Right ), dot( vectorWs, Up ), dot( vectorWs, Forward ) ); }
    float3 PointToSpace( float3 positionWs ) { return ToSpace( positionWs - g_vCameraPositionWs ); }

    // A point on the ray through this viewport uv, in cluster space. Perspective rays scale with depth.
    float3 RayPoint( float2 uv )
    {
        float2 ndc = float2( uv.x, 1.0f - uv.y ) * 2.0f - 1.0f;
        float4 positionHs = mul( g_matProjectionToWorld, float4( ndc, 1.0f, 1.0f ) );
        return ToSpace( positionHs.xyz / positionHs.w );
    }

    float2 AtDepth( float3 rayPoint, float depth )
    {
        return Ortho ? rayPoint.xy : rayPoint.xy * ( depth / rayPoint.z );
    }

    // The box around viewport uvs [uvMin, uvMax] between two depths
    void Bounds( float2 uvMin, float2 uvMax, float depthNear, float depthFar, out float3 boxMin, out float3 boxMax )
    {
        float3 r0 = RayPoint( uvMin );
        float3 r1 = RayPoint( float2( uvMax.x, uvMin.y ) );
        float3 r2 = RayPoint( float2( uvMin.x, uvMax.y ) );
        float3 r3 = RayPoint( uvMax );

        float2 a = AtDepth( r0, depthNear ), b = AtDepth( r1, depthNear ), c = AtDepth( r2, depthNear ), d = AtDepth( r3, depthNear );
        float2 e = AtDepth( r0, depthFar ), f = AtDepth( r1, depthFar ), g = AtDepth( r2, depthFar ), h = AtDepth( r3, depthFar );

        float2 lo = min( min( min( a, b ), min( c, d ) ), min( min( e, f ), min( g, h ) ) );
        float2 hi = max( max( max( a, b ), max( c, d ) ), max( max( e, f ), max( g, h ) ) );
        boxMin = float3( lo, depthNear );
        boxMax = float3( hi, depthFar );
    }
};

// Stage the cluster-to-envmap transform once per envmap. Its Frobenius norm bounds the stretch of the cluster's radius.
struct EnvMapBounds
{
    float3 Origin;
    float3 Right;
    float3 Up;
    float3 Forward;
    float3 BoxMin;
    float3 BoxMax;
    float Feathering;
    float Stretch;

    static EnvMapBounds Load( ClusterSpace space, uint index )
    {
        float4x3 m = EnvMapWorldToLocal( index );
        EnvMapBounds envMap;
        envMap.Origin = mul( float4( g_vCameraPositionWs, 1.0f ), m ).xyz;
        envMap.Right = mul( float4( space.Right, 0.0f ), m ).xyz;
        envMap.Up = mul( float4( space.Up, 0.0f ), m ).xyz;
        envMap.Forward = mul( float4( space.Forward, 0.0f ), m ).xyz;
        envMap.BoxMin = EnvMapBoxMins( index );
        envMap.BoxMax = EnvMapBoxMaxs( index );
        envMap.Feathering = EnvMapFeathering( index );
        envMap.Stretch = sqrt( dot( m[0], m[0] ) + dot( m[1], m[1] ) + dot( m[2], m[2] ) );
        return envMap;
    }

    float3 ToLocal( float3 position ) { return Origin + Right * position.x + Up * position.y + Forward * position.z; }

    void Store( uint slot )
    {
        SharedEnvMap[0][slot] = float4( Right, Feathering );
        SharedEnvMap[1][slot] = float4( Up, Stretch );
        SharedEnvMap[2][slot] = float4( Forward, BoxMax.z );
        SharedEnvMap[3][slot] = float4( Origin, BoxMin.x );
        SharedEnvMap[4][slot] = float4( BoxMin.yz, BoxMax.xy );
    }

    static EnvMapBounds Staged( uint slot )
    {
        float4 a = SharedEnvMap[0][slot], b = SharedEnvMap[1][slot], c = SharedEnvMap[2][slot], d = SharedEnvMap[3][slot], e = SharedEnvMap[4][slot];
        EnvMapBounds envMap;
        envMap.Right = a.xyz;
        envMap.Up = b.xyz;
        envMap.Forward = c.xyz;
        envMap.Origin = d.xyz;
        envMap.BoxMin = float3( d.w, e.xy );
        envMap.BoxMax = float3( e.zw, c.w );
        envMap.Feathering = a.w;
        envMap.Stretch = b.w;
        return envMap;
    }
};

struct ClusterBox
{
    float3 Min;
    float3 Max;
    float4 Sphere;

    static ClusterBox From( ClusterSpace space, uint3 first, uint3 last )
    {
        ClusterBox box;
        float2 uvMin = float2( first.xy ) * ClusterInvCounts.xy;
        float2 uvMax = float2( last.xy + 1 ) * ClusterInvCounts.xy;
        space.Bounds( uvMin, uvMax, Cluster::SliceToDepth( first.z ), Cluster::SliceToDepth( last.z + 1 ), box.Min, box.Max );
        box.Sphere = float4( ( box.Min + box.Max ) * 0.5f, length( box.Max - box.Min ) * 0.5f );
        return box;
    }

    bool TouchesSphere( float4 sphere )
    {
        float3 outside = max( 0.0f, max( Min - sphere.xyz, sphere.xyz - Max ) );
        return dot( outside, outside ) <= sphere.w * sphere.w;
    }

    // A spot's cone against this box's bounding sphere (Wronski, "Cull that cone!", 2017).
    // Only meaningful under 90 degrees; wider cones are left to the bounding sphere.
    bool TouchesCone( float4 apex, float4 axis )
    {
        if ( axis.w < 0.0f )
            return true;

        float3 v = Sphere.xyz - apex.xyz;
        float alongAxis = dot( v, axis.xyz );

        // An area light: anything not behind it
        if ( axis.w == 0.0f )
            return alongAxis >= -Sphere.w;

        float acrossAxis = sqrt( max( dot( v, v ) - alongAxis * alongAxis, 0.0f ) );
        float sine = sqrt( max( 1.0f - axis.w * axis.w, 0.0f ) );
        float distanceToCone = axis.w * acrossAxis - alongAxis * sine;

        return distanceToCone <= Sphere.w && alongAxis <= Sphere.w + apex.w && alongAxis >= -Sphere.w;
    }

    bool TouchesLight( float4 sphere, float4 apex, float4 axis )
    {
        return TouchesSphere( sphere ) && TouchesCone( apex, axis );
    }

    // An envmap's box, in its own space. The cluster's sphere moves into that space with the largest stretch
    // the matrix can give it (bounded by its Frobenius norm), so a scaled envmap is never missed.
    bool TouchesEnvMap( EnvMapBounds envMap )
    {
        float feather = max( envMap.Feathering, 0.0f );
        float3 boxMin = envMap.BoxMin - feather;
        float3 boxMax = envMap.BoxMax + feather;

        float3 center = envMap.ToLocal( Sphere.xyz );
        float radius = Sphere.w * envMap.Stretch;

        float3 outside = max( 0.0f, max( boxMin - center, center - boxMax ) );
        return dot( outside, outside ) <= radius * radius;
    }

    // Transform the cluster's half extents with the absolute matrix for a tighter test on long clusters. Include the
    // pixel shader's feathering, half-unit border and rounding margin.
    bool TouchesEnvMapBox( EnvMapBounds envMap )
    {
        float grow = max( envMap.Feathering, 0.0f ) + 1.5f;
        float3 boxMin = envMap.BoxMin - grow;
        float3 boxMax = envMap.BoxMax + grow;

        float3 halfSize = ( Max - Min ) * 0.5f;
        float3 center = envMap.ToLocal( ( Min + Max ) * 0.5f );
        float3 extent = abs( envMap.Right ) * halfSize.x + abs( envMap.Up ) * halfSize.y + abs( envMap.Forward ) * halfSize.z;

        return all( center + extent >= boxMin ) && all( center - extent <= boxMax );
    }
};

// Each item becomes a bounding sphere and, for spots, a cone, in cluster space
void LightBounds( ClusterSpace space, uint index, out float4 sphere, out float4 apex, out float4 axis )
{
    BinnedLight light = BinnedLightBufferV2[index];
    float3 position = space.PointToSpace( light.GetPosition() );
    float range = light.Radius;
    float outerCos = light.SpotLightInnerOuterConeCosines.y;

    sphere = float4( position, range );
    apex = float4( position, range );
    axis = float4( space.ToSpace( light.GetDirection() ), -2.0f );

    if ( light.IsAreaLight() )
    {
        // Barn doors make a beam of it
        float behind;
        axis.w = 0.0f;
        outerCos = AreaLight::From( light ).BeamCosine( light, behind );
        if ( outerCos > 0.0f )
        {
            position -= axis.xyz * behind;
            range += behind;
            apex = float4( position, range );
        }
    }

    if ( light.IsSpotLight() && outerCos > 0.0f )
    {
        axis.w = outerCos;

        // The smallest sphere around the cone capped by the light's range
        if ( outerCos >= 0.70710678f )
        {
            float radius = range / ( 2.0f * outerCos );
            sphere = float4( position + axis.xyz * radius, radius );
        }
        else
        {
            float sine = sqrt( 1.0f - outerCos * outerCos );
            sphere = float4( position + axis.xyz * ( range * outerCos ), range * sine );
        }
    }
}

// ClusterFeature bits a light adds to every cluster it reaches
uint LightFeatures( uint index )
{
    return BinnedLightBufferV2[index].LightModulatorCount > 0 ? ClusterFeature_LightModulators : 0;
}

float4 DecalBounds( ClusterSpace space, uint index )
{
    Decal decal = DecalBuffer[index];
    return float4( space.PointToSpace( decal.GetCenter() ), decal.GetRadius() );
}

// Each lane stages one candidate. Clearing the alternate mask while this batch runs leaves two barriers per batch, one
// to publish the records and one before reuse.
uint2 PublishCandidates( uint batch, uint groupIndex, bool candidate )
{
    uint parity = batch & 1;
    if ( groupIndex < 2 )
        SharedMask[parity ^ 1][groupIndex] = 0;
    if ( candidate )
        InterlockedOr( SharedMask[parity][groupIndex >> 5], 1u << ( groupIndex & 31 ) );

    GroupMemoryBarrierWithGroupSync();
    return uint2( SharedMask[parity][0], SharedMask[parity][1] );
}

void EndBatch()
{
    GroupMemoryBarrierWithGroupSync();
}

// The lowest set bit of a 64-bit mask, cleared. The mask is the same in every thread, so the loop is uniform.
uint PopLowest( inout uint2 mask )
{
    if ( mask.x != 0 )
    {
        uint bit = firstbitlow( mask.x );
        mask.x &= mask.x - 1;
        return bit;
    }

    uint bit = firstbitlow( mask.y );
    mask.y &= mask.y - 1;
    return 32 + bit;
}

[numthreads( GROUP_SIZE_X, GROUP_SIZE_Y, GROUP_SIZE_Z )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID, uint3 vGroupId : SV_GroupID, uint nGroupIndex : SV_GroupIndex )
{
    // No early return: every thread has to reach the barriers
    const uint3 counts = uint3( ClusterCounts.xyz );
    const bool active = all( vThreadId < counts );
    const uint flatIndex = active ? Cluster::Flatten( vThreadId ) : 0;

    ClusterSpace space = ClusterSpace::Create();

    const uint3 groupFirst = vGroupId * uint3( GROUP_SIZE_X, GROUP_SIZE_Y, GROUP_SIZE_Z );
    const uint3 groupLast = min( groupFirst + uint3( GROUP_SIZE_X - 1, GROUP_SIZE_Y - 1, GROUP_SIZE_Z - 1 ), counts - 1 );
    ClusterBox groupBox = ClusterBox::From( space, groupFirst, groupLast );

    const uint3 clusterCoord = min( vThreadId, counts - 1 );
    ClusterBox clusterBox = ClusterBox::From( space, clusterCoord, clusterCoord );

    if ( nGroupIndex < 2 )
        SharedMask[0][nGroupIndex] = 0;
    GroupMemoryBarrierWithGroupSync();

    uint batch = 0;

    {
        const uint itemCount = NumDynamicLights;
        const uint capacity = Cluster::Capacity( ClusterItemType_Light );
        const uint baseOffset = Cluster::IndexBase( ClusterItemType_Light, flatIndex );
        uint count = 0;
        uint features = 0;

        for ( uint first = 0; first < itemCount; first += GROUP_SIZE, batch++ )
        {
            const uint item = first + nGroupIndex;
            bool candidate = false;

            if ( item < itemCount )
            {
                float4 sphere, apex, axis;
                LightBounds( space, item, sphere, apex, axis );
                SharedSphere[nGroupIndex] = sphere;
                SharedApex[nGroupIndex] = apex;
                SharedAxis[nGroupIndex] = axis;
                SharedFeatures[nGroupIndex] = LightFeatures( item );
                candidate = groupBox.TouchesLight( sphere, apex, axis );
            }

            uint2 mask = PublishCandidates( batch, nGroupIndex, candidate );

            [loop]
            while ( any( mask != 0 ) )
            {
                const uint slot = PopLowest( mask );
                if ( active && clusterBox.TouchesLight( SharedSphere[slot], SharedApex[slot], SharedAxis[slot] ) )
                {
                    // Overflow marks a cluster that dropped a touching light because its list was full.
                    if ( count < capacity )
                    {
                        ClusterItemIndices[baseOffset + count] = first + slot;
                        features |= SharedFeatures[slot];
                        count++;
                    }
                    else
                    {
                        features |= ClusterFeature_Overflow;
                    }
                }
            }

            EndBatch();
        }

        if ( active )
            ClusterItemCounts[Cluster::CountSlot( ClusterItemType_Light, flatIndex )] = count | ( features << ClusterFeatureShift );
    }

    {
        const uint itemCount = NumDecals;
        const uint capacity = Cluster::Capacity( ClusterItemType_Decal );
        const uint baseOffset = Cluster::IndexBase( ClusterItemType_Decal, flatIndex );
        uint count = 0;

        for ( uint first = 0; first < itemCount; first += GROUP_SIZE, batch++ )
        {
            const uint item = first + nGroupIndex;
            bool candidate = false;

            if ( item < itemCount )
            {
                float4 sphere = DecalBounds( space, item );
                SharedSphere[nGroupIndex] = sphere;
                candidate = groupBox.TouchesSphere( sphere );
            }

            uint2 mask = PublishCandidates( batch, nGroupIndex, candidate );

            [loop]
            while ( any( mask != 0 ) )
            {
                const uint slot = PopLowest( mask );
                if ( active && count < capacity && clusterBox.TouchesSphere( SharedSphere[slot] ) )
                {
                    ClusterItemIndices[baseOffset + count] = first + slot;
                    count++;
                }
            }

            EndBatch();
        }

        if ( active )
            ClusterItemCounts[Cluster::CountSlot( ClusterItemType_Decal, flatIndex )] = count;
    }

    // Visit candidate envmaps in index order to keep each cluster's list sorted.
    {
        // Compute pixel bounds here to limit register lifetimes. Include two pixels on each side for quad-based cluster
        // selection and one percent in depth for logarithmic slice rounding.
        ClusterBox pixelBox;
        {
            float2 pad = 2.0f * ClusterScreenParams.zw;
            float2 uvMin = float2( clusterCoord.xy ) * ClusterInvCounts.xy - pad;
            float2 uvMax = float2( clusterCoord.xy + 1 ) * ClusterInvCounts.xy + pad;
            space.Bounds( uvMin, uvMax, Cluster::SliceToDepth( clusterCoord.z ) * 0.99f, Cluster::SliceToDepth( clusterCoord.z + 1 ) * 1.01f, pixelBox.Min, pixelBox.Max );
            pixelBox.Sphere = 0;
        }

        // The group's, padded the same: it holds every cluster's pixel box, so an envmap it misses no cluster of the group takes
        ClusterBox groupPixelBox;
        {
            float2 pad = 2.0f * ClusterScreenParams.zw;
            float2 uvMin = float2( groupFirst.xy ) * ClusterInvCounts.xy - pad;
            float2 uvMax = float2( groupLast.xy + 1 ) * ClusterInvCounts.xy + pad;
            space.Bounds( uvMin, uvMax, Cluster::SliceToDepth( groupFirst.z ) * 0.99f, Cluster::SliceToDepth( groupLast.z + 1 ) * 1.01f, groupPixelBox.Min, groupPixelBox.Max );
            groupPixelBox.Sphere = 0;
        }

        const uint itemCount = NumEnvironmentMaps;
        const bool boxTest = ClusterCapacitiesVec.w != 0;
        const uint capacity = Cluster::Capacity( ClusterItemType_EnvMap );
        const uint baseOffset = Cluster::IndexBase( ClusterItemType_EnvMap, flatIndex );
        uint count = 0;
        uint features = 0;

        for ( uint first = 0; first < itemCount; first += GROUP_SIZE, batch++ )
        {
            const uint item = first + nGroupIndex;
            bool candidate = false;

            if ( item < itemCount )
            {
                EnvMapBounds envMap = EnvMapBounds::Load( space, item );
                envMap.Store( nGroupIndex );
                candidate = groupBox.TouchesEnvMap( envMap ) && ( !boxTest || groupPixelBox.TouchesEnvMapBox( envMap ) );
            }

            uint2 mask = PublishCandidates( batch, nGroupIndex, candidate );

            [loop]
            while ( any( mask != 0 ) )
            {
                const uint slot = PopLowest( mask );
                if ( active )
                {
                    EnvMapBounds envMap = EnvMapBounds::Staged( slot );
                    if ( clusterBox.TouchesEnvMap( envMap ) && ( !boxTest || pixelBox.TouchesEnvMapBox( envMap ) ) )
                    {
                        if ( count < capacity )
                            ClusterItemIndices[baseOffset + count++] = first + slot;
                        else
                            features |= ClusterFeature_Overflow;
                    }
                }
            }

            EndBatch();
        }

        if ( active )
            ClusterItemCounts[Cluster::CountSlot( ClusterItemType_EnvMap, flatIndex )] = count | ( features << ClusterFeatureShift );
    }
}

