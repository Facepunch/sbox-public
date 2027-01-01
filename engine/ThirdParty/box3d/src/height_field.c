// SPDX-FileCopyrightText: 2025 Erin Catto
// SPDX-License-Identifier: MIT

#include "aabb.h"
#include "algorithm.h"
#include "body.h"
#include "core.h"
#include "shape.h"
#include "simd.h"

#include "box3d/collision.h"
#include "box3d/constants.h"
#include "box3d/math_functions.h"

#include <stddef.h>
#include <stdio.h>
#include <string.h>

/*
	Convention

	index = row * columnCount + column
	height = minHeight + heightScale * compressedHeights[index];

	column = index % columnCount;
	row = index / columnCount;

	x-axis : columns
	z-axis : rows

	00 --- 01 --- 02 --- 03 X
	|  0   |  1   |  2   |
	04 --- 05 --- 06 --- 07
	|  3   |  4   |  5   |
	08 --- 09 --- 10 --- 11
	|  6   |  7   |  8   |
	12 --- 13 --- 14 --- 15
	Z

	The quads exist before the column and row ends: row < rowCount - 1 and column < columnCount - 1
	quadIndex = row * (columnCount - 1) + column

	Quad origin index from quad index (needs row):
	index = quadIndex + row * columnCount

	Triangle index is related to the quad index
	triangleIndex = 2 * quadIndex + (0/1)
	quadIndex = triangleIndex / 2

	Row and column from quad index:
	row = quadIndex / (columnCount - 1)
	column = quadIndex - row * (columnCount - 1)

	The triangle diagonal is fixed.

	triangle0 = {00, 04, 01} -> {11, 21, 12}
	triangle1 = {04, 05, 01} -> {22, 12, 21}

	11      12
	00 ---- 01
	|     / |
	| 0 / 1 | 1
	| /     |
	04 ---- 05
	21     22

	For adjacency we have

	   NA
	   00 ---- 01 ---- 02
	   |     / |     / |
	NA | 0 / 1 | 2 / 3 |
	   | /     | /     |
	   04 ---- 05 ---- 06
	   |     / |     / |
	NA | 6 / 7 | 8 / 9 |
	   | /     | /     |
	   08 ---- 09 ---- 10

	   0: NA, NA, 1
	   1: 0, 6, 2

	Triangle layouts

	   11  3  12
	   1 ----  3
	   |     /
	 1 | 0 / 2
	   | /
	   2
	   21

			  12
			  2
			/ |
		2 / 1 | 1
		/     |
	   3 ---- 1
	   21  3  22
 */

#ifndef SBOX
static b3Vec3 b3GetGridPoint( const float* heights, int columnCount, b3Vec3 scale, int row, int column )
{
	return b3Mul( scale, (b3Vec3){ (float)column, heights[row * columnCount + column], (float)row } );
}

static b3Vec3 b3GetGridTriangleNormal( const float* heights, int columnCount, b3Vec3 scale, int row, int column, bool odd )
{
	b3Vec3 point11 = b3GetGridPoint( heights, columnCount, scale, row, column );
	b3Vec3 point12 = b3GetGridPoint( heights, columnCount, scale, row, column + 1 );
	b3Vec3 point21 = b3GetGridPoint( heights, columnCount, scale, row + 1, column );
	b3Vec3 point22 = b3GetGridPoint( heights, columnCount, scale, row + 1, column + 1 );

	b3Vec3 v1 = odd ? point22 : point11;
	b3Vec3 v2 = odd ? point12 : point21;
	b3Vec3 v3 = odd ? point21 : point12;
	return b3Normalize( b3Cross( b3Sub( v2, v1 ), b3Sub( v3, v1 ) ) );
}

// Mark vertices as flat or concave.
static void b3MarkGridEdge( uint8_t* vertexFlags, int index1, int index2, b3Vec3 point1, b3Vec3 point2, b3Vec3 normal1,
							b3Vec3 normal2, bool clockwise )
{
	b3Vec3 outward = b3Cross( b3Normalize( b3Sub( point2, point1 ) ), normal1 );
	float angle = b3Atan2( b3Dot( normal2, outward ), b3Dot( normal2, normal1 ) );

	// Quantize to match the mesh rule.
	int8_t quantized = b3QuantizeEdgeAngle( clockwise ? -angle : angle );

	if ( quantized != 0 )
	{
		vertexFlags[index1] = (uint8_t)( vertexFlags[index1] & ~b3_flatVertex );
		vertexFlags[index2] = (uint8_t)( vertexFlags[index2] & ~b3_flatVertex );
	}

	if ( quantized < 0 )
	{
		vertexFlags[index1] |= b3_concaveVertex;
		vertexFlags[index2] |= b3_concaveVertex;
	}
}

static void b3MarkGridBoundary( uint8_t* vertexFlags, int index1, int index2 )
{
	vertexFlags[index1] = (uint8_t)( vertexFlags[index1] & ~b3_flatVertex );
	vertexFlags[index2] = (uint8_t)( vertexFlags[index2] & ~b3_flatVertex );
}
#endif

b3HeightFieldData* b3CreateHeightField( const b3HeightFieldDef* data )
{
	int columnCount = data->countX;
	int rowCount = data->countZ;

	int heightCount = columnCount * rowCount;
	B3_ASSERT( heightCount >= 4 );

	int cellCount = ( columnCount - 1 ) * ( rowCount - 1 );
	int triangleCount = 2 * cellCount;

	// Single blob: struct followed by the height, material, and flag arrays. Layout
	// mirrors b3HullData/b3MeshData so the recording path can copy it with one memcpy.
	size_t byteCount = b3AlignUp8( sizeof( b3HeightFieldData ) );
	int heightsOffset = (int)byteCount;
	byteCount += b3AlignUp8( heightCount * sizeof( uint16_t ) );
	int materialOffset = (int)byteCount;
	byteCount += b3AlignUp8( cellCount * sizeof( uint8_t ) );
	int flagsOffset = (int)byteCount;
	byteCount += b3AlignUp8( triangleCount * sizeof( uint8_t ) );
	int vertexFlagOffset = (int)byteCount;
	byteCount += b3AlignUp8( (size_t)( ( heightCount + 7 ) / 8 ) );

	// Zero the whole blob so alignment padding is defined. The construction-time hash
	// sweeps raw bytes and would otherwise pick up uninitialized padding.
	b3HeightFieldData* hf = (b3HeightFieldData*)b3Alloc( byteCount );
	memset( hf, 0, byteCount );

	hf->version = B3_HEIGHT_FIELD_VERSION;
	hf->byteCount = (int)byteCount;
	hf->scale = data->scale;
	hf->columnCount = columnCount;
	hf->rowCount = rowCount;
	hf->heightsOffset = heightsOffset;
	hf->materialOffset = materialOffset;
	hf->flagsOffset = flagsOffset;
	hf->vertexFlagOffset = vertexFlagOffset;
	hf->clockwise = data->clockwiseWinding;

	uint16_t* compressedHeights = (uint16_t*)( (intptr_t)hf + heightsOffset );
	uint8_t* materialIndices = (uint8_t*)( (intptr_t)hf + materialOffset );
#ifndef SBOX
	uint8_t* flags = (uint8_t*)( (intptr_t)hf + flagsOffset );
#endif

	const float* heights = data->heights;

	B3_ASSERT( data->globalMinimumHeight <= data->globalMaximumHeight );
	hf->minHeight = data->globalMinimumHeight;
	hf->maxHeight = data->globalMaximumHeight;

	float height = b3MaxFloat( hf->maxHeight - hf->minHeight, B3_LINEAR_SLOP );
	hf->heightScale = height / UINT16_MAX;

#ifndef SBOX
	float lowerHeightBound = hf->maxHeight;
	float upperHeightBound = hf->minHeight;
#endif

	float invHeightScale = 1.0f / hf->heightScale;
	for ( int i = 0; i < heightCount; ++i )
	{
		float clampedHeight = b3ClampFloat( heights[i], hf->minHeight, hf->maxHeight );
		float scaledHeight = ( clampedHeight - hf->minHeight ) * invHeightScale;
		compressedHeights[i] = (uint16_t)( b3MinFloat( scaledHeight, (float)UINT16_MAX ) );

#ifndef SBOX
		lowerHeightBound = b3MinFloat( lowerHeightBound, clampedHeight );
		upperHeightBound = b3MaxFloat( upperHeightBound, clampedHeight );
#endif
	}

#ifndef SBOX
	// Use decompressed heights for accurate convexity metrics.
	float* decompressedHeights = (float*)b3Alloc( heightCount * sizeof( float ) );
	for ( int i = 0; i < heightCount; ++i )
	{
		decompressedHeights[i] = hf->minHeight + hf->heightScale * compressedHeights[i];
	}
	heights = decompressedHeights;
#endif

	if ( data->materialIndices != NULL )
	{
		for ( int i = 0; i < cellCount; ++i )
		{
			materialIndices[i] = data->materialIndices[i];
		}
	}
	else
	{
		for ( int i = 0; i < cellCount; ++i )
		{
			materialIndices[i] = 0;
		}
	}

#ifdef SBOX
	b3UpdateHeightFieldDataRegion( hf, 0, 0, rowCount, columnCount );
	return hf;
}

static b3ParallelFcn* b3_parallelFcn = NULL;

void b3SetParallelFcn( b3ParallelFcn* parallelFcn )
{
	b3_parallelFcn = parallelFcn;
}

// Flags are found for a tile at a time, which is small enough to stay in cache. A vertex has a bit, and rows can share a
// byte. Tiles of 8 rows that start at a multiple of 8 don't, so each row of tiles can be on its own thread.
#define B3_FLAG_TILE_ROWS 8
#define B3_FLAG_TILE_COLUMNS 64

typedef struct b3FlagCell
{
	// Triangle 0 is 11, 21, 12 and triangle 1 is 22, 12, 21
	b3Vec3 normals[2];

	// The edges of triangle 0: to the cell on the left, to triangle 1 and to the cell above
	uint8_t edges[3];

	// It's in the field and not a hole
	bool solid;
} b3FlagCell;

enum
{
	b3_sharpEdge = 1,
	b3_concaveEdge = 2,
};

// How the ground turns at the edge from point1 to point2 of a triangle: 0 if that's too little to matter
static uint8_t b3ClassifyFlagEdge( b3Vec3 point1, b3Vec3 point2, b3Vec3 normal, b3Vec3 neighborNormal, bool clockwise )
{
	b3Vec3 outward = b3Cross( b3Normalize( b3Sub( point2, point1 ) ), normal );
	float sine = b3Dot( neighborNormal, outward );
	float cosine = b3Dot( neighborNormal, normal );
	sine = clockwise ? -sine : sine;

	// An angle is flat below 1/254 of a half turn. Most are well to one side of that
	if ( cosine > 0.0f && b3AbsFloat( sine ) < 0.01f * cosine )
	{
		return 0;
	}
	if ( cosine > 0.0f && b3AbsFloat( sine ) > 0.02f * cosine )
	{
		return sine < 0.0f ? b3_concaveEdge : b3_sharpEdge;
	}

	int8_t quantized = b3QuantizeEdgeAngle( b3Atan2( sine, cosine ) );
	return quantized == 0 ? 0 : quantized < 0 ? b3_concaveEdge : b3_sharpEdge;
}

static uint8_t b3GetFlagEdge( const b3FlagCell* cell, int edge, const b3FlagCell* neighbor )
{
	return cell->solid && neighbor->solid ? cell->edges[edge] : cell->solid || neighbor->solid ? b3_sharpEdge : 0;
}

// The flags of a triangle for one of its edges, given how far the neighbor's other vertex is from its plane
static int b3GetConcaveFlags( float separation, float cosAngle, int concave, int inverseConcave )
{
	const float cos5Deg = 0.9962f;
	return ( separation > 0.0f || cosAngle > cos5Deg ? concave : 0 ) |
		   ( separation < 0.0f || cosAngle > cos5Deg ? inverseConcave : 0 );
}

// Update the vertices in [rowBegin, rowEnd) and [columnBegin, columnEnd) and the cells that start at them
static void b3UpdateHeightFieldFlagTile( b3HeightFieldData* hf, int rowBegin, int columnBegin, int rowEnd, int columnEnd )
{
	int columnCount = hf->columnCount;
	int cellRowCount = hf->rowCount - 1;
	int cellColumnCount = columnCount - 1;
	const uint16_t* heights = b3GetHeightFieldCompressedHeights( hf );
	const uint8_t* materialIndices = b3GetHeightFieldMaterialIndices( hf );
	uint8_t* flags = (uint8_t*)( (intptr_t)hf + hf->flagsOffset );
	uint8_t* vertexBits = (uint8_t*)( (intptr_t)hf + hf->vertexFlagOffset );
	bool clockwise = hf->clockwise != 0;

	// The vertices from one before the tile to two after it, and the cells from one before to one after
	b3Vec3 points[B3_FLAG_TILE_ROWS + 3][B3_FLAG_TILE_COLUMNS + 3];
	b3FlagCell cells[B3_FLAG_TILE_ROWS + 2][B3_FLAG_TILE_COLUMNS + 2];
	int firstRow = rowBegin - 1, firstColumn = columnBegin - 1;
	int cellRows = rowEnd - rowBegin + 2, cellColumns = columnEnd - columnBegin + 2;

	for ( int i = 0; i <= cellRows; ++i )
	{
		int row = firstRow + i;
		if ( row < 0 || row > cellRowCount )
		{
			continue;
		}

		int left = b3MaxInt( -firstColumn, 0 );
		int right = b3MinInt( cellColumns, cellColumnCount - firstColumn );
		for ( int j = left; j <= right; ++j )
		{
			int column = firstColumn + j;
			float height = hf->minHeight + hf->heightScale * heights[row * columnCount + column];
			points[i][j] = b3Mul( hf->scale, (b3Vec3){ (float)column, height, (float)row } );
		}
	}

	for ( int i = 0; i < cellRows; ++i )
	{
		int row = firstRow + i;
		for ( int j = 0; j < cellColumns; ++j )
		{
			int column = firstColumn + j;
			b3FlagCell* cell = &cells[i][j];
			cell->solid = row >= 0 && row < cellRowCount && column >= 0 && column < cellColumnCount &&
						  materialIndices[row * cellColumnCount + column] != B3_HEIGHT_FIELD_HOLE;
			if ( cell->solid == false )
			{
				continue;
			}

			b3Vec3 p11 = points[i][j], p12 = points[i][j + 1], p21 = points[i + 1][j], p22 = points[i + 1][j + 1];
			cell->normals[0] = b3MakeNormalFromPoints( p11, p21, p12 );
			cell->normals[1] = b3MakeNormalFromPoints( p22, p12, p21 );
			cell->edges[1] = b3ClassifyFlagEdge( p21, p12, cell->normals[0], cell->normals[1], clockwise );
			if ( j > 0 && cells[i][j - 1].solid )
			{
				cell->edges[0] = b3ClassifyFlagEdge( p11, p21, cell->normals[0], cells[i][j - 1].normals[1], clockwise );
			}
			if ( i > 0 && cells[i - 1][j].solid )
			{
				cell->edges[2] = b3ClassifyFlagEdge( p12, p11, cell->normals[0], cells[i - 1][j].normals[1], clockwise );
			}
		}
	}

	for ( int i = 1; i <= rowEnd - rowBegin; ++i )
	{
		int row = firstRow + i;
		for ( int j = 1; j <= columnEnd - columnBegin; ++j )
		{
			int column = firstColumn + j;
			const b3FlagCell* cell = &cells[i][j];
			const b3FlagCell* top = &cells[i - 1][j];
			const b3FlagCell* left = &cells[i][j - 1];
			const b3FlagCell* corner = &cells[i - 1][j - 1];

			// The vertex's six edges
			int edges = b3GetFlagEdge( cell, 0, left ) | b3GetFlagEdge( cell, 2, top ) | b3GetFlagEdge( top, 0, corner ) |
						b3GetFlagEdge( left, 2, corner ) | b3GetFlagEdge( top, 1, top ) | b3GetFlagEdge( left, 1, left );
			int index = row * columnCount + column;
			uint8_t mask = (uint8_t)( 1 << ( index & 7 ) );
			vertexBits[index >> 3] = edges == b3_sharpEdge ? (uint8_t)( vertexBits[index >> 3] | mask )
														   : (uint8_t)( vertexBits[index >> 3] & ~mask );

			if ( row >= cellRowCount || column >= cellColumnCount )
			{
				continue;
			}

			int flags1 = 0, flags2 = 0;
			if ( cell->solid )
			{
				const b3FlagCell* bottom = &cells[i + 1][j];
				const b3FlagCell* right = &cells[i][j + 1];
				b3Plane plane1 = { cell->normals[0], b3Dot( cell->normals[0], points[i][j] ) };
				b3Plane plane2 = { cell->normals[1], b3Dot( cell->normals[1], points[i + 1][j + 1] ) };

				flags1 = b3GetConcaveFlags( b3PlaneSeparation( plane1, points[i + 1][j + 1] ), b3Dot( plane1.normal, plane2.normal ),
											b3_concaveEdge2, b3_inverseConcaveEdge2 );
				flags2 = flags1;
				if ( top->solid )
				{
					flags1 |= b3GetConcaveFlags( b3PlaneSeparation( plane1, points[i - 1][j + 1] ),
												 b3Dot( plane1.normal, top->normals[1] ), b3_concaveEdge3, b3_inverseConcaveEdge3 );
				}
				if ( left->solid )
				{
					flags1 |= b3GetConcaveFlags( b3PlaneSeparation( plane1, points[i + 1][j - 1] ),
												 b3Dot( plane1.normal, left->normals[1] ), b3_concaveEdge1, b3_inverseConcaveEdge1 );
				}
				if ( bottom->solid )
				{
					flags2 |= b3GetConcaveFlags( b3PlaneSeparation( plane2, points[i + 2][j] ),
												 b3Dot( plane2.normal, bottom->normals[0] ), b3_concaveEdge3, b3_inverseConcaveEdge3 );
				}
				if ( right->solid )
				{
					flags2 |= b3GetConcaveFlags( b3PlaneSeparation( plane2, points[i][j + 2] ),
												 b3Dot( plane2.normal, right->normals[0] ), b3_concaveEdge1, b3_inverseConcaveEdge1 );
				}
			}

			int triangleIndex = 2 * ( row * cellColumnCount + column );
			flags[triangleIndex] = (uint8_t)flags1;
			flags[triangleIndex + 1] = (uint8_t)flags2;
		}
	}
}

typedef struct b3FlagRegion
{
	b3HeightFieldData* hf;
	int rowBegin, columnBegin, rowEnd, columnEnd;
} b3FlagRegion;

static void b3UpdateHeightFieldFlagTiles( int index, void* context )
{
	const b3FlagRegion* region = context;
	int first = ( region->rowBegin / B3_FLAG_TILE_ROWS + index ) * B3_FLAG_TILE_ROWS;
	int rowBegin = b3MaxInt( first, region->rowBegin );
	int rowEnd = b3MinInt( first + B3_FLAG_TILE_ROWS, region->rowEnd );
	for ( int column = region->columnBegin; column < region->columnEnd; column += B3_FLAG_TILE_COLUMNS )
	{
		b3UpdateHeightFieldFlagTile( region->hf, rowBegin, column, rowEnd,
									 b3MinInt( column + B3_FLAG_TILE_COLUMNS, region->columnEnd ) );
	}
}

// Refresh the derived data after heights in vertex rows [rowBegin, rowEnd) and columns [columnBegin, columnEnd)
// changed, or materials in the cells with the same range. Bounds and hash cover the whole field, edge flags
// only the cells the change can reach.
void b3UpdateHeightFieldDataRegion( b3HeightFieldData* hf, int rowBegin, int columnBegin, int rowEnd, int columnEnd )
{
	int columnCount = hf->columnCount;
	int rowCount = hf->rowCount;
	int heightCount = rowCount * columnCount;
	const uint16_t* compressedHeights = b3GetHeightFieldCompressedHeights( hf );

	rowBegin = b3ClampInt( rowBegin, 0, rowCount );
	rowEnd = b3ClampInt( rowEnd, rowBegin, rowCount );
	columnBegin = b3ClampInt( columnBegin, 0, columnCount );
	columnEnd = b3ClampInt( columnEnd, columnBegin, columnCount );

	// Decoding is monotonic, so the bounds come straight from the compressed extremes
	int lowerCompressed = UINT16_MAX;
	int upperCompressed = 0;
	for ( int i = 0; i < heightCount; ++i )
	{
		int compressed = compressedHeights[i];
		lowerCompressed = compressed < lowerCompressed ? compressed : lowerCompressed;
		upperCompressed = compressed > upperCompressed ? compressed : upperCompressed;
	}

	float lowerHeightBound = hf->minHeight + hf->heightScale * lowerCompressed;
	float upperHeightBound = hf->minHeight + hf->heightScale * upperCompressed;
	hf->aabb.lowerBound = (b3Vec3){ 0.0f, hf->scale.y * lowerHeightBound, 0.0f };
	hf->aabb.upperBound =
		(b3Vec3){ hf->scale.x * ( columnCount - 1 ), hf->scale.y * upperHeightBound, hf->scale.z * ( rowCount - 1 ) };

	// A cell's flags read the vertices of the cell and its four neighbours, so a changed vertex row r
	// reaches cells r - 2 to r + 1. A changed cell reaches its direct neighbours.
	b3FlagRegion region = {
		hf,
		b3MaxInt( rowBegin - 2, 0 ),
		b3MaxInt( columnBegin - 2, 0 ),
		b3MinInt( rowEnd + 2, rowCount ),
		b3MinInt( columnEnd + 2, columnCount ),
	};

	int count = ( region.rowEnd - 1 ) / B3_FLAG_TILE_ROWS - region.rowBegin / B3_FLAG_TILE_ROWS + 1;
	if ( b3_parallelFcn != NULL && count > 1 )
	{
		b3_parallelFcn( b3UpdateHeightFieldFlagTiles, count, &region );
	}
	else
	{
		for ( int i = 0; i < count; ++i )
		{
			b3UpdateHeightFieldFlagTiles( i, &region );
		}
	}

	hf->hash = 0;
	hf->hash = b3Hash64NonZero( (const uint8_t*)hf, hf->byteCount );
}
#else

	hf->aabb.lowerBound = (b3Vec3){ 0.0f, hf->scale.y * lowerHeightBound, 0.0f };
	hf->aabb.upperBound =
		(b3Vec3){ hf->scale.x * ( hf->columnCount - 1 ), hf->scale.y * upperHeightBound, hf->scale.z * ( hf->rowCount - 1 ) };

	float cos5Deg = 0.9962f;
	b3Vec3 scale = hf->scale;

	int triangleIndex = 0;
	for ( int row = 0; row < rowCount - 1; ++row )
	{
		for ( int column = 0; column < columnCount - 1; ++column )
		{
			// todo compute convexity flags
			// This requires a couple things
			// - determine all 3 adjacent triangles for each triangle
			// - consider clockwise winding
			// - consider borders where there is no adjacent triangle

			int triangleIndex1 = triangleIndex;
			int triangleIndex2 = triangleIndex + 1;
			triangleIndex += 2;

			int cellIndex = row * ( columnCount - 1 ) + column;

			if ( materialIndices[cellIndex] == B3_HEIGHT_FIELD_HOLE )
			{
				continue;
			}

			int flags1 = 0;
			int flags2 = 0;

			b3Plane plane1, plane2;
			b3Vec3 center1, center2;

			int index11 = row * columnCount + column;
			int index12 = index11 + 1;
			int index21 = ( row + 1 ) * columnCount + column;
			int index22 = index21 + 1;

			{
				float height11 = heights[index11];
				float height12 = heights[index12];
				float height21 = heights[index21];
				float height22 = heights[index22];

				float x1 = (float)( column );
				float x2 = (float)( column + 1 );
				float z1 = (float)( row );
				float z2 = (float)( row + 1 );

				// triangle 0 : 11, 21, 12
				b3Vec3 vs0[3];
				vs0[0] = b3Mul( scale, (b3Vec3){ x1, height11, z1 } );
				vs0[1] = b3Mul( scale, (b3Vec3){ x1, height21, z2 } );
				vs0[2] = b3Mul( scale, (b3Vec3){ x2, height12, z1 } );
				plane1 = b3MakePlaneFromPoints( vs0[0], vs0[1], vs0[2] );

				center1 = b3MulSV( 1.0f / 3.0f, b3Add( b3Add( vs0[0], vs0[1] ), vs0[2] ) );

				// triangle 1 : 22, 12, 21
				b3Vec3 vs1[3];
				vs1[0] = b3Mul( scale, (b3Vec3){ x2, height22, z2 } );
				vs1[1] = b3Mul( scale, (b3Vec3){ x2, height12, z1 } );
				vs1[2] = b3Mul( scale, (b3Vec3){ x1, height21, z2 } );
				plane2 = b3MakePlaneFromPoints( vs1[0], vs1[1], vs1[2] );

				center2 = b3MulSV( 1.0f / 3.0f, b3Add( b3Add( vs1[0], vs1[1] ), vs1[2] ) );

				float separation = b3PlaneSeparation( plane1, vs1[0] );
				float cosAngle = b3Dot( plane1.normal, plane2.normal );
				if ( separation > 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_concaveEdge2;
					flags2 |= b3_concaveEdge2;
				}
				if ( separation < 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_inverseConcaveEdge2;
					flags2 |= b3_inverseConcaveEdge2;
				}
			}

			B3_UNUSED( center1 );
			B3_UNUSED( center2 );

			// top
			int topCellIndex = ( row - 1 ) * ( columnCount - 1 ) + column;
			if ( row > 0 && materialIndices[topCellIndex] != B3_HEIGHT_FIELD_HOLE )
			{
				B3_ASSERT( 0 <= topCellIndex && topCellIndex < cellCount );

				int r = row - 1;
				int c = column;

				int i11 = r * columnCount + c;
				int i12 = i11 + 1;
				int i21 = ( r + 1 ) * columnCount + c;
				int i22 = i21 + 1;

				B3_ASSERT( i21 == index11 );
				B3_ASSERT( i22 == index12 );

				// float h11 = heights[i11];
				float h12 = heights[i12];
				float h21 = heights[i21];
				float h22 = heights[i22];

				float x1 = (float)( c );
				float x2 = (float)( c + 1 );
				float z1 = (float)( r );
				float z2 = (float)( r + 1 );

				// triangle 1
				b3Vec3 vs[3];
				vs[0] = b3Mul( scale, (b3Vec3){ x2, h22, z2 } );
				vs[1] = b3Mul( scale, (b3Vec3){ x2, h12, z1 } );
				vs[2] = b3Mul( scale, (b3Vec3){ x1, h21, z2 } );

				b3Vec3 n = b3Normalize( b3Cross( b3Sub( vs[1], vs[0] ), b3Sub( vs[2], vs[0] ) ) );

				float separation = b3PlaneSeparation( plane1, vs[1] );
				float cosAngle = b3Dot( plane1.normal, n );
				if ( separation > 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_concaveEdge3;
				}
				if ( separation < 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_inverseConcaveEdge3;
				}
			}

			int bottomCellIndex = ( row + 1 ) * ( columnCount - 1 ) + column;
			if ( row + 1 < rowCount - 1 && materialIndices[bottomCellIndex] != B3_HEIGHT_FIELD_HOLE )
			{
				B3_ASSERT( 0 <= bottomCellIndex && bottomCellIndex < cellCount );

				int r = row + 1;
				int c = column;

				int i11 = r * columnCount + c;
				int i12 = i11 + 1;
				int i21 = ( r + 1 ) * columnCount + c;
				// int i22 = i21 + 1;

				B3_ASSERT( i11 == index21 );
				B3_ASSERT( i12 == index22 );

				float h11 = heights[i11];
				float h12 = heights[i12];
				float h21 = heights[i21];
				// float h22 = heights[i22];

				float x1 = (float)( c );
				float x2 = (float)( c + 1 );
				float z1 = (float)( r );
				float z2 = (float)( r + 1 );

				// triangle 0
				b3Vec3 vs[3];
				vs[0] = b3Mul( scale, (b3Vec3){ x1, h11, z1 } );
				vs[1] = b3Mul( scale, (b3Vec3){ x1, h21, z2 } );
				vs[2] = b3Mul( scale, (b3Vec3){ x2, h12, z1 } );

				b3Vec3 n = b3Normalize( b3Cross( b3Sub( vs[1], vs[0] ), b3Sub( vs[2], vs[0] ) ) );

				float separation = b3PlaneSeparation( plane2, vs[1] );
				float cosAngle = b3Dot( plane2.normal, n );
				if ( separation > 0.0f || cosAngle > cos5Deg )
				{
					flags2 |= b3_concaveEdge3;
				}
				if ( separation < 0.0f || cosAngle > cos5Deg )
				{
					flags2 |= b3_inverseConcaveEdge3;
				}
			}

			int leftCellIndex = row * ( columnCount - 1 ) + column - 1;
			if ( column - 1 >= 0 && materialIndices[leftCellIndex] != B3_HEIGHT_FIELD_HOLE )
			{
				B3_ASSERT( 0 <= leftCellIndex && leftCellIndex < cellCount );

				int r = row;
				int c = column - 1;

				int i11 = r * columnCount + c;
				int i12 = i11 + 1;
				int i21 = ( r + 1 ) * columnCount + c;
				int i22 = i21 + 1;

				B3_ASSERT( i12 == index11 );
				B3_ASSERT( i22 == index21 );

				// float h11 = heights[i11];
				float h12 = heights[i12];
				float h21 = heights[i21];
				float h22 = heights[i22];

				float x1 = (float)( c );
				float x2 = (float)( c + 1 );
				float z1 = (float)( r );
				float z2 = (float)( r + 1 );

				// triangle 1
				b3Vec3 vs[3];
				vs[0] = b3Mul( scale, (b3Vec3){ x2, h22, z2 } );
				vs[1] = b3Mul( scale, (b3Vec3){ x2, h12, z1 } );
				vs[2] = b3Mul( scale, (b3Vec3){ x1, h21, z2 } );

				b3Vec3 n = b3Normalize( b3Cross( b3Sub( vs[1], vs[0] ), b3Sub( vs[2], vs[0] ) ) );

				float separation = b3PlaneSeparation( plane1, vs[2] );
				float cosAngle = b3Dot( plane1.normal, n );
				if ( separation > 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_concaveEdge1;
				}
				if ( separation < 0.0f || cosAngle > cos5Deg )
				{
					flags1 |= b3_inverseConcaveEdge1;
				}
			}

			int rightCellIndex = row * ( columnCount - 1 ) + column + 1;
			if ( column + 1 < columnCount - 1 && materialIndices[rightCellIndex] != B3_HEIGHT_FIELD_HOLE )
			{
				B3_ASSERT( 0 <= rightCellIndex && rightCellIndex < cellCount );

				int r = row;
				int c = column + 1;

				int i11 = r * columnCount + c;
				int i12 = i11 + 1;
				int i21 = ( r + 1 ) * columnCount + c;
				// int i22 = i21 + 1;

				B3_ASSERT( i11 == index12 );
				B3_ASSERT( i21 == index22 );

				float h11 = heights[i11];
				float h12 = heights[i12];
				float h21 = heights[i21];
				// float h22 = heights[i22];

				float x1 = (float)( c );
				float x2 = (float)( c + 1 );
				float z1 = (float)( r );
				float z2 = (float)( r + 1 );

				// triangle 0
				b3Vec3 vs[3];
				vs[0] = b3Mul( scale, (b3Vec3){ x1, h11, z1 } );
				vs[1] = b3Mul( scale, (b3Vec3){ x1, h21, z2 } );
				vs[2] = b3Mul( scale, (b3Vec3){ x2, h12, z1 } );

				b3Vec3 n = b3Normalize( b3Cross( b3Sub( vs[1], vs[0] ), b3Sub( vs[2], vs[0] ) ) );

				float separation = b3PlaneSeparation( plane2, vs[2] );
				float cosAngle = b3Dot( plane2.normal, n );
				if ( separation > 0.0f || cosAngle > cos5Deg )
				{
					flags2 |= b3_concaveEdge1;
				}
				if ( separation < 0.0f || cosAngle > cos5Deg )
				{
					flags2 |= b3_inverseConcaveEdge1;
				}
			}

			B3_ASSERT( 0 <= flags1 && flags1 <= UINT8_MAX );
			B3_ASSERT( 0 <= flags2 && flags2 <= UINT8_MAX );

			flags[triangleIndex1] = (uint8_t)flags1;
			flags[triangleIndex2] = (uint8_t)flags2;
		}
	}

	B3_ASSERT( triangleIndex == triangleCount );

	// b3MeshVertexFlags
	uint8_t* vertexFlags = (uint8_t*)b3Alloc( heightCount * sizeof( uint8_t ) );
	memset( vertexFlags, b3_flatVertex, heightCount * sizeof( uint8_t ) );

	bool clockwise = hf->clockwise != 0;
	int cellColumnCount = columnCount - 1;
	int cellRowCount = rowCount - 1;

	for ( int row = 0; row < rowCount; ++row )
	{
		for ( int column = 0; column < columnCount; ++column )
		{
			int index = row * columnCount + column;
			b3Vec3 point = b3GetGridPoint( heights, columnCount, scale, row, column );

			if ( column < cellColumnCount )
			{
				bool below = row < cellRowCount && materialIndices[row * cellColumnCount + column] != B3_HEIGHT_FIELD_HOLE;
				bool above =
					row > 0 && materialIndices[( row - 1 ) * cellColumnCount + column] != B3_HEIGHT_FIELD_HOLE;
				if ( below && above )
				{
					b3Vec3 next = b3GetGridPoint( heights, columnCount, scale, row, column + 1 );
					b3Vec3 normal1 = b3GetGridTriangleNormal( heights, columnCount, scale, row, column, false );
					b3Vec3 normal2 = b3GetGridTriangleNormal( heights, columnCount, scale, row - 1, column, true );
					b3MarkGridEdge( vertexFlags, index + 1, index, next, point, normal1, normal2, clockwise );
				}
				else if ( below || above )
				{
					b3MarkGridBoundary( vertexFlags, index, index + 1 );
				}
			}

			if ( row < cellRowCount )
			{
				bool right =
					column < cellColumnCount && materialIndices[row * cellColumnCount + column] != B3_HEIGHT_FIELD_HOLE;
				bool left = column > 0 && materialIndices[row * cellColumnCount + column - 1] != B3_HEIGHT_FIELD_HOLE;
				if ( right && left )
				{
					b3Vec3 next = b3GetGridPoint( heights, columnCount, scale, row + 1, column );
					b3Vec3 normal1 = b3GetGridTriangleNormal( heights, columnCount, scale, row, column, false );
					b3Vec3 normal2 = b3GetGridTriangleNormal( heights, columnCount, scale, row, column - 1, true );
					b3MarkGridEdge( vertexFlags, index, index + columnCount, point, next, normal1, normal2, clockwise );
				}
				else if ( right || left )
				{
					b3MarkGridBoundary( vertexFlags, index, index + columnCount );
				}
			}

			if ( row < cellRowCount && column < cellColumnCount &&
				 materialIndices[row * cellColumnCount + column] != B3_HEIGHT_FIELD_HOLE )
			{
				b3Vec3 point21 = b3GetGridPoint( heights, columnCount, scale, row + 1, column );
				b3Vec3 point12 = b3GetGridPoint( heights, columnCount, scale, row, column + 1 );
				b3Vec3 normal1 = b3GetGridTriangleNormal( heights, columnCount, scale, row, column, false );
				b3Vec3 normal2 = b3GetGridTriangleNormal( heights, columnCount, scale, row, column, true );
				b3MarkGridEdge( vertexFlags, index + columnCount, index + 1, point21, point12, normal1, normal2, clockwise );
			}
		}
	}

	uint8_t* vertexBits = (uint8_t*)( (intptr_t)hf + vertexFlagOffset );
	for ( int i = 0; i < heightCount; ++i )
	{
		if ( vertexFlags[i] == 0 )
		{
			vertexBits[i >> 3] |= (uint8_t)( 1 << ( i & 7 ) );
		}
	}

	b3Free( vertexFlags, heightCount * sizeof( uint8_t ) );
	b3Free( decompressedHeights, heightCount * sizeof( float ) );

	hf->hash = 0;
	hf->hash = b3Hash64NonZero( (const uint8_t*)hf, hf->byteCount );

	return hf;
}
#endif

// Decode the four corner vertices of a height field cell into local space.
// Output order matches the index naming used throughout this file:
// corners[0] = (column, row), corners[1] = (column + 1, row),
// corners[2] = (column, row + 1), corners[3] = (column + 1, row + 1).
#ifdef SBOX
static inline void b3GetHeightFieldCellCornersWithHeights( const b3HeightFieldData* hf, int row, int column, b3Vec3 corners[4],
														const uint16_t* heights )
#else
static inline void b3GetHeightFieldCellCorners( const b3HeightFieldData* hf, int row, int column, b3Vec3 corners[4] )
#endif
{
	B3_ASSERT( 0 <= row && row < hf->rowCount - 1 && 0 <= column && column < hf->columnCount - 1 );

	int columnCount = hf->columnCount;
	int index11 = row * columnCount + column;
	int index12 = index11 + 1;
	int index21 = ( row + 1 ) * columnCount + column;
	int index22 = index21 + 1;

	float minHeight = hf->minHeight;
	float heightScale = hf->heightScale;
#ifndef SBOX
	const uint16_t* heights = b3GetHeightFieldCompressedHeights( hf );
#endif

	float height11 = minHeight + heightScale * heights[index11];
	float height12 = minHeight + heightScale * heights[index12];
	float height21 = minHeight + heightScale * heights[index21];
	float height22 = minHeight + heightScale * heights[index22];

	float x1 = (float)( column );
	float x2 = (float)( column + 1 );
	float z1 = (float)( row );
	float z2 = (float)( row + 1 );

	b3Vec3 scale = hf->scale;
	corners[0] = b3Mul( scale, (b3Vec3){ x1, height11, z1 } );
	corners[1] = b3Mul( scale, (b3Vec3){ x2, height12, z1 } );
	corners[2] = b3Mul( scale, (b3Vec3){ x1, height21, z2 } );
	corners[3] = b3Mul( scale, (b3Vec3){ x2, height22, z2 } );
}

#ifdef SBOX
static inline void b3GetHeightFieldCellCorners( const b3HeightFieldData* hf, int row, int column, b3Vec3 corners[4] )
{
	b3GetHeightFieldCellCornersWithHeights( hf, row, column, corners, b3GetHeightFieldCompressedHeights( hf ) );
}

static b3CastOutput b3ShapeCastHeightFieldWithHeights( const b3HeightFieldData* heightField, const b3ShapeCastInput* input,
													const uint16_t* heights, const uint8_t* materials );

b3CastOutput b3ShapeCastHeightField( const b3HeightFieldData* heightField, const b3ShapeCastInput* input )
{
	return b3ShapeCastHeightFieldWithHeights( heightField, input, b3GetHeightFieldCompressedHeights( heightField ),
											b3GetHeightFieldMaterialIndices( heightField ) );
}

b3CastOutput b3RayCastHeightFieldSamples( const b3HeightFieldData* heightField, const uint16_t* heights,
										const b3RayCastInput* input )
{
	b3ShapeCastInput shapeCastInput = { 0 };
	shapeCastInput.proxy = (b3ShapeProxy){ &input->origin, 1, 0.0f };
	shapeCastInput.translation = input->translation;
	shapeCastInput.maxFraction = input->maxFraction;
	return b3ShapeCastHeightFieldWithHeights( heightField, &shapeCastInput, heights, NULL );
}
#endif

b3Triangle b3GetHeightFieldTriangle( const b3HeightFieldData* heightField, int triangleIndex )
{
	B3_ASSERT( 0 <= triangleIndex );
	B3_ASSERT( triangleIndex < 2 * ( heightField->columnCount - 1 ) * ( heightField->rowCount - 1 ) );

	b3Triangle triangle;
	int columnCount = heightField->columnCount;
	int quadIndex = triangleIndex >> 1;
	int row = quadIndex / ( columnCount - 1 );
	int column = quadIndex - row * ( columnCount - 1 );

	int index11 = row * columnCount + column;
	int index12 = index11 + 1;
	int index21 = ( row + 1 ) * columnCount + column;
	int index22 = index21 + 1;

	int cellIndex = row * ( columnCount - 1 ) + column;

	B3_ASSERT( quadIndex == cellIndex );
	B3_ASSERT( b3GetHeightFieldMaterialIndices( heightField )[cellIndex] != B3_HEIGHT_FIELD_HOLE );
	B3_UNUSED( cellIndex );

	b3Vec3 corners[4];
	b3GetHeightFieldCellCorners( heightField, row, column, corners );

	if ( ( triangleIndex & 1 ) == 0 )
	{
		triangle.vertices[0] = corners[0];
		triangle.vertices[1] = corners[2];
		triangle.vertices[2] = corners[1];
		triangle.i1 = index11;
		triangle.i2 = index21;
		triangle.i3 = index12;
	}
	else
	{
		triangle.vertices[0] = corners[3];
		triangle.vertices[1] = corners[1];
		triangle.vertices[2] = corners[2];
		triangle.i1 = index22;
		triangle.i2 = index12;
		triangle.i3 = index21;
	}

	if ( heightField->clockwise )
	{
		B3_SWAP( triangle.vertices[1], triangle.vertices[2] );
		B3_SWAP( triangle.i2, triangle.i3 );
	}

	return triangle;
}

int b3GetHeightFieldMaterial( const b3HeightFieldData* heightField, int triangleIndex )
{
	B3_ASSERT( 0 <= triangleIndex );
	B3_ASSERT( triangleIndex < 2 * ( heightField->columnCount - 1 ) * ( heightField->rowCount - 1 ) );

	int cellIndex = triangleIndex >> 1;
	return b3GetHeightFieldMaterialIndices( heightField )[cellIndex];
}

bool b3GetHeightFieldNeighborNormal( const b3HeightFieldData* heightField, int triangleIndex, int edgeIndex, b3Vec3* normal )
{
	B3_ASSERT( 0 <= triangleIndex && triangleIndex < b3GetHeightFieldTriangleCount( heightField ) );
	B3_ASSERT( 0 <= edgeIndex && edgeIndex < 3 );

	if ( heightField->clockwise )
	{
		// Reflected
		edgeIndex = 2 - edgeIndex;
	}

	int cellColumnCount = heightField->columnCount - 1;
	int cellRowCount = heightField->rowCount - 1;
	int cellIndex = triangleIndex >> 1;
	int row = cellIndex / cellColumnCount;
	int column = cellIndex - row * cellColumnCount;
	bool odd = ( triangleIndex & 1 ) == 1;

	// Get the row and column for the neighbor cell.
	if ( edgeIndex == 0 )
	{
		column += odd ? 1 : -1;
	}
	else if ( edgeIndex == 2 )
	{
		row += odd ? 1 : -1;
	}

	if ( row < 0 || row >= cellRowCount || column < 0 || column >= cellColumnCount )
	{
		return false;
	}

	int neighborCell = row * cellColumnCount + column;

	const uint8_t* materialIndices = b3GetHeightFieldMaterialIndices( heightField );
	if ( materialIndices[neighborCell] == B3_HEIGHT_FIELD_HOLE )
	{
		return false;
	}

	b3Triangle neighbor = b3GetHeightFieldTriangle( heightField, 2 * neighborCell + ( odd ? 0 : 1 ) );
	b3Vec3 e1 = b3Sub( neighbor.vertices[1], neighbor.vertices[0] );
	b3Vec3 e2 = b3Sub( neighbor.vertices[2], neighbor.vertices[0] );
	*normal = b3Normalize( b3Cross( e1, e2 ) );
	return true;
}

bool b3IsHeightFieldVertexConvex( const b3HeightFieldData* heightField, int triangleIndex, int vertexIndex )
{
	B3_ASSERT( 0 <= triangleIndex && triangleIndex < b3GetHeightFieldTriangleCount( heightField ) );
	B3_ASSERT( 0 <= vertexIndex && vertexIndex < 3 );

	if ( heightField->vertexFlagOffset == 0 )
	{
		return false;
	}

	if ( heightField->clockwise )
	{
		vertexIndex = ( 3 - vertexIndex ) % 3;
	}

	int columnCount = heightField->columnCount;
	int cellIndex = triangleIndex >> 1;
	int row = cellIndex / ( columnCount - 1 );
	int column = cellIndex - row * ( columnCount - 1 );

	int offsets[2][3] = {
		{ 0, columnCount, 1 },
		{ columnCount + 1, 1, columnCount },
	};

	int index = row * columnCount + column + offsets[triangleIndex & 1][vertexIndex];
	const uint8_t* vertexBits = (const uint8_t*)( (intptr_t)heightField + heightField->vertexFlagOffset );
	return ( vertexBits[index >> 3] & ( 1 << ( index & 7 ) ) ) != 0;
}

int b3GetHeightFieldVertexTriangles( const b3HeightFieldData* heightField, int vertex, int triangles[6] )
{
	int columnCount = heightField->columnCount;
	int cellColumnCount = columnCount - 1;
	int cellRowCount = heightField->rowCount - 1;
	int row = vertex / columnCount;
	int column = vertex - row * columnCount;

	int rowOffsets[4] = { 0, 0, -1, -1 };
	int columnOffsets[4] = { 0, -1, 0, -1 };
	int firstParity[4] = { 0, 0, 0, 1 };
	int lastParity[4] = { 0, 1, 1, 1 };

	const uint8_t* materialIndices = b3GetHeightFieldMaterialIndices( heightField );
	int count = 0;
	for ( int i = 0; i < 4; ++i )
	{
		int cellRow = row + rowOffsets[i];
		int cellColumn = column + columnOffsets[i];
		if ( cellRow < 0 || cellRow >= cellRowCount || cellColumn < 0 || cellColumn >= cellColumnCount )
		{
			continue;
		}

		int cellIndex = cellRow * cellColumnCount + cellColumn;
		if ( materialIndices[cellIndex] == B3_HEIGHT_FIELD_HOLE )
		{
			continue;
		}

		for ( int parity = firstParity[i]; parity <= lastParity[i]; ++parity )
		{
			triangles[count] = 2 * cellIndex + parity;
			count += 1;
		}
	}

	return count;
}

b3AABB b3ComputeHeightFieldAABB( const b3HeightFieldData* shape, b3Transform transform )
{
	return b3AABB_Transform( transform, shape->aabb );
}

b3CastOutput b3RayCastHeightField( const b3HeightFieldData* heightField, const b3RayCastInput* input )
{
	b3ShapeCastInput shapeCastInput = { 0 };
	shapeCastInput.proxy = (b3ShapeProxy){ &input->origin, 1, 0.0f };
	shapeCastInput.translation = input->translation;
	shapeCastInput.maxFraction = input->maxFraction;

	return b3ShapeCastHeightField( heightField, &shapeCastInput );
}

// todo advance cast to the grid border immediately if it starts outside the row/column range
// todo terminate the cast immediately if it leaves the row/column range
#ifdef SBOX
static b3CastOutput b3ShapeCastHeightFieldWithHeights( const b3HeightFieldData* heightField, const b3ShapeCastInput* input,
													const uint16_t* heights, const uint8_t* materials )
#else
b3CastOutput b3ShapeCastHeightField( const b3HeightFieldData* heightField, const b3ShapeCastInput* input )
#endif
{
	b3AABB shapeBounds = b3MakeAABB( input->proxy.points, input->proxy.count, input->proxy.radius );
	b3Vec3 shapeTranslation = input->translation;
	b3Vec3 scale = heightField->scale;

	// The shape start is the center of the proxy.
	b3Vec3 shapeStart = b3AABB_Center( shapeBounds );
	b3Vec3 shapeDelta = b3MulSV( input->maxFraction, shapeTranslation );
	b3Vec3 shapeEnd = b3Add( shapeStart, shapeDelta );

	b3CastOutput result = { 0 };

	b3Vec3 shapeExtents = b3AABB_Extents( shapeBounds );
	b3Vec3 margin = { B3_MAX_AABB_MARGIN, B3_MAX_AABB_MARGIN, B3_MAX_AABB_MARGIN };
	b3AABB combinedBounds = { b3Sub( b3Sub( heightField->aabb.lowerBound, shapeExtents ), margin ),
							  b3Add( b3Add( heightField->aabb.upperBound, shapeExtents ), margin ) };

	float minFraction, maxFraction;
	bool intersects = b3RayCastAABB( combinedBounds, shapeStart, shapeEnd, &minFraction, &maxFraction );
	if ( intersects == false )
	{
		return result;
	}

	// These are for walking the grid, not the triangle cast.
	// The triangle cast uses the unclamped ray and fraction.
	b3Vec3 clampedStart = b3MulAdd( shapeStart, minFraction, shapeDelta );
	b3Vec3 clampedDelta = b3MulSV( maxFraction - minFraction, shapeDelta );
	b3Vec3 clampedEnd = b3Add( clampedStart, clampedDelta );

	// Preserve the un-shifted center sweep. clampedStart/clampedEnd get pushed out to the
	// leading box corner below to drive the grid DDA, but the swept-volume AABB used to
	// cull cells must stay centered on the actual shape path.
	b3Vec3 centerStart = clampedStart;
	b3Vec3 centerEnd = clampedEnd;

	// The grid traversal starts from the leading shape bounds corner
	float signX, signZ;
	if ( shapeTranslation.x >= 0.0f )
	{
		clampedStart.x += shapeExtents.x;
		signX = 1.0f;
	}
	else
	{
		clampedStart.x -= shapeExtents.x;
		signX = -1.0f;
	}

	if ( shapeTranslation.z >= 0.0f )
	{
		clampedStart.z += shapeExtents.z;
		signZ = 1.0f;
	}
	else
	{
		clampedStart.z -= shapeExtents.z;
		signZ = -1.0f;
	}

	// Shift the end as well
	clampedEnd = b3Add( clampedStart, clampedDelta );

	// Row and column range for the shape cast
	int columnStart = (int)floorf( clampedStart.x / scale.x );
	int columnEnd = (int)floorf( clampedEnd.x / scale.x );
	int rowStart = (int)floorf( clampedStart.z / scale.z );
	int rowEnd = (int)floorf( clampedEnd.z / scale.z );

	b3Vec3 absClampedDelta = b3Abs( clampedDelta );

	// Precompute increments for row and column traversal.
	// The ray can be slightly tilted yet remain within a single row or column
	// once rasterized.
	float deltaAlphaX;
	float nextFractionX;
	int deltaColumn;

	if ( columnStart < columnEnd )
	{
		B3_ASSERT( absClampedDelta.x > 0.0f );

		// Going forward on x columns
		deltaAlphaX = scale.x / absClampedDelta.x;
		nextFractionX = ( scale.x * ( columnStart + 1 ) - clampedStart.x ) / absClampedDelta.x;
		deltaColumn = 1;
	}
	else if ( columnEnd < columnStart )
	{
		B3_ASSERT( absClampedDelta.x > 0.0f );

		// Going backwards on x columns
		deltaAlphaX = scale.x / absClampedDelta.x;
		nextFractionX = ( clampedStart.x - scale.x * columnStart ) / absClampedDelta.x;
		deltaColumn = -1;
	}
	else
	{
		// Cast stays in a single column
		deltaAlphaX = 0.0f;
		nextFractionX = FLT_MAX;
		deltaColumn = 0;
	}

	float deltaAlphaZ;
	float nextFractionZ;
	int deltaRow;

	if ( rowStart < rowEnd )
	{
		B3_ASSERT( absClampedDelta.z > 0.0f );

		// Going forward on z rows
		deltaAlphaZ = scale.z / absClampedDelta.z;
		nextFractionZ = ( scale.z * ( rowStart + 1 ) - clampedStart.z ) / absClampedDelta.z;
		deltaRow = 1;
	}
	else if ( rowEnd < rowStart )
	{
		B3_ASSERT( absClampedDelta.z > 0.0f );

		// Going backwards on z rows
		deltaAlphaZ = scale.z / absClampedDelta.z;
		nextFractionZ = ( clampedStart.z - scale.z * rowStart ) / absClampedDelta.z;
		deltaRow = -1;
	}
	else
	{
		// Cast stays in a single row
		deltaAlphaZ = 0.0f;
		nextFractionZ = FLT_MAX;
		deltaRow = 0;
	}

	// Column and row range for 2D projected initial shape bounds
	int boxColumnHead = columnStart;
	int boxRowHead = rowStart;

	int boxColumnTail = (int)floorf( ( clampedStart.x - 2.0f * signX * shapeExtents.x ) / scale.x );
	int boxRowTail = (int)floorf( ( clampedStart.z - 2.0f * signZ * shapeExtents.z ) / scale.z );

	float bestFraction = input->maxFraction;

	// nextFractionX / nextFractionZ advance in units of the clamped sweep
	// [minFraction, maxFraction], but bestFraction is a fraction of the full input
	// translation. Precompute the affine map from clamped space to input space so
	// the loop termination test compares like with like. Otherwise it can exit
	// early and miss a closer hit in a later cell.
	float gridFractionScale = input->maxFraction * ( maxFraction - minFraction );
	float gridFractionOffset = input->maxFraction * minFraction;

	int rowCount = heightField->rowCount;
	int columnCount = heightField->columnCount;
	int cellCount = ( heightField->rowCount - 1 ) * ( heightField->columnCount - 1 );
	B3_UNUSED( cellCount );

	b3ShapeCastPairInput pairInput = { 0 };
	pairInput.proxyB = input->proxy;
	pairInput.transform = b3Transform_identity;
	pairInput.translationB = input->translation;
	pairInput.canEncroach = input->canEncroach;

	b3AABB castBounds;
	castBounds.lowerBound = b3Sub( b3Min( centerStart, centerEnd ), shapeExtents );
	castBounds.upperBound = b3Add( b3Max( centerStart, centerEnd ), shapeExtents );

	// The ray origin is the center of the shape.
	b3V32 rayOrigin = b3LoadV( &shapeStart.x );
	b3V32 rayTranslation = b3LoadV( &shapeTranslation.x );

	bool clockwise = heightField->clockwise;

	while ( true )
	{
		int column1, column2;
		if ( boxColumnTail < boxColumnHead )
		{
			column1 = boxColumnTail;
			column2 = boxColumnHead;
		}
		else
		{
			column1 = boxColumnHead;
			column2 = boxColumnTail;
		}

		int row1, row2;
		if ( boxRowTail < boxRowHead )
		{
			row1 = boxRowTail;
			row2 = boxRowHead;
		}
		else
		{
			row1 = boxRowHead;
			row2 = boxRowTail;
		}

		for ( int row = row1; row <= row2; ++row )
		{
			if ( row < 0 || rowCount - 1 <= row )
			{
				continue;
			}

			for ( int column = column1; column <= column2; ++column )
			{
				if ( column < 0 || columnCount - 1 <= column )
				{
					continue;
				}

				int cellIndex = row * ( columnCount - 1 ) + column;
				B3_ASSERT( cellIndex < cellCount );

#ifdef SBOX
				uint8_t materialIndex = materials != NULL ? materials[cellIndex] : 0;
#else
				uint8_t materialIndex = b3GetHeightFieldMaterialIndices( heightField )[cellIndex];
#endif
				if ( materialIndex == B3_HEIGHT_FIELD_HOLE )
				{
					continue;
				}

				b3Vec3 corners[4];
#ifdef SBOX
				b3GetHeightFieldCellCornersWithHeights( heightField, row, column, corners, heights );
#else
				b3GetHeightFieldCellCorners( heightField, row, column, corners );
#endif
				b3Vec3 point11 = corners[0];
				b3Vec3 point12 = corners[1];
				b3Vec3 point21 = corners[2];
				b3Vec3 point22 = corners[3];

				if ( clockwise )
				{
					B3_SWAP( point12, point21 );
				}

				// I know the min/max x and z values, but not the min/max heights.
				b3AABB bounds;
				bounds.lowerBound = b3Min( b3Min( point11, point12 ), b3Min( point21, point22 ) );
				bounds.upperBound = b3Max( b3Max( point11, point12 ), b3Max( point21, point22 ) );

				if ( b3AABB_Overlaps( castBounds, bounds ) == false )
				{
					continue;
				}

				int quadIndex = row * ( columnCount - 1 ) + column;
				int triangleIndex1 = 2 * quadIndex;
				int triangleIndex2 = triangleIndex1 + 1;

				if ( input->proxy.count == 1 && input->proxy.radius == 0.0f )
				{
					// Ray cast
					{
						b3V32 vertex1 = b3LoadV( &point11.x );
						b3V32 vertex2 = b3LoadV( &point21.x );
						b3V32 vertex3 = b3LoadV( &point12.x );

						float alpha = b3IntersectRayTriangle( rayOrigin, rayTranslation, vertex1, vertex2, vertex3 );
						B3_ASSERT( 0 <= alpha && alpha <= 1.0f );

						if ( alpha < bestFraction )
						{
							b3Vec3 edge1 = b3Sub( point21, point11 );
							b3Vec3 edge2 = b3Sub( point12, point11 );
							b3Vec3 normal = b3Cross( edge1, edge2 );

							result.point = b3MulAdd( shapeStart, alpha, shapeTranslation );
							result.normal = b3Normalize( normal );
							result.fraction = alpha;
							result.triangleIndex = triangleIndex1;
							result.materialIndex = materialIndex;
							result.hit = true;
							bestFraction = alpha;
						}
					}

					{
						b3V32 vertex1 = b3LoadV( &point22.x );
						b3V32 vertex2 = b3LoadV( &point12.x );
						b3V32 vertex3 = b3LoadV( &point21.x );

						float alpha = b3IntersectRayTriangle( rayOrigin, rayTranslation, vertex1, vertex2, vertex3 );
						B3_ASSERT( 0 <= alpha && alpha <= 1.0f );

						if ( alpha < bestFraction )
						{
							b3Vec3 edge1 = b3Sub( point22, point21 );
							b3Vec3 edge2 = b3Sub( point12, point21 );
							b3Vec3 normal = b3Cross( edge1, edge2 );

							result.point = b3MulAdd( shapeStart, alpha, shapeTranslation );
							result.normal = b3Normalize( normal );
							result.fraction = alpha;
							result.triangleIndex = triangleIndex2;
							result.materialIndex = materialIndex;
							result.hit = true;
							bestFraction = alpha;
						}
					}
				}
				else
				{
					// Shape cast
					{
						// shapeStart is the center of the proxy.
						float signedVolume = b3SignedVolume( point11, point21, point12, shapeStart );

						if ( signedVolume >= 0.0f )
						{
							// Shift origin to first vertex
							b3Vec3 origin = point11;
							b3Vec3 triangleVertices[] = { b3Vec3_zero, b3Sub( point21, origin ), b3Sub( point12, origin ) };
							pairInput.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };
							pairInput.maxFraction = bestFraction;
							pairInput.transform.p = b3Neg( origin );

							b3CastOutput pairOutput = b3ShapeCast( &pairInput );

							if ( pairOutput.hit )
							{
								bestFraction = pairOutput.fraction;
								result = pairOutput;
								result.point = b3Add( result.point, origin );
								result.triangleIndex = triangleIndex1;
								result.materialIndex = materialIndex;
							}
						}
					}

					{
						// shapeStart is the center of the proxy.
						float signedVolume = b3SignedVolume( point21, point22, point12, shapeStart );

						if ( signedVolume >= 0.0f )
						{
							// Shift origin to first vertex
							b3Vec3 origin = point21;
							b3Vec3 triangleVertices[] = { b3Vec3_zero, b3Sub( point22, origin ), b3Sub( point12, origin ) };
							pairInput.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };
							pairInput.maxFraction = bestFraction;
							pairInput.transform.p = b3Neg( origin );

							b3CastOutput pairOutput = b3ShapeCast( &pairInput );

							if ( pairOutput.hit )
							{
								bestFraction = pairOutput.fraction;
								result = pairOutput;
								result.point = b3Add( result.point, origin );
								result.triangleIndex = triangleIndex2;
								result.materialIndex = materialIndex;
							}
						}
					}
				}
			}
		}

		// These fractions always increase to guarantee the loop eventually exits.
		// Map them from clamped-sweep space into input-translation space before
		// comparing against bestFraction.
		float inputFractionX = nextFractionX == FLT_MAX ? FLT_MAX : gridFractionOffset + nextFractionX * gridFractionScale;
		float inputFractionZ = nextFractionZ == FLT_MAX ? FLT_MAX : gridFractionOffset + nextFractionZ * gridFractionScale;
		if ( inputFractionX > bestFraction && inputFractionZ > bestFraction )
		{
			break;
		}

		// Advance the cast to the next column or row
		if ( nextFractionX <= nextFractionZ )
		{
			if ( boxColumnHead == columnEnd )
			{
				// Hit the end already
				break;
			}

			// Advance to next column
			boxColumnHead += deltaColumn;

			// Build a single column to cast
			boxColumnTail = boxColumnHead;

			if ( shapeExtents.z == 0.0f )
			{
				// Single row
				boxRowTail = boxRowHead;
			}
			else
			{
				// Rasterize shape row
				float rowIntercept = clampedStart.z + nextFractionX * clampedDelta.z;
				boxRowTail = (int)floorf( ( rowIntercept - 2.0f * signZ * shapeExtents.z ) / scale.z );
			}

			nextFractionX += deltaAlphaX;
		}
		else
		{
			if ( boxRowHead == rowEnd )
			{
				// Hit the end already
				break;
			}

			// Advance to next row
			boxRowHead += deltaRow;

			// Build a single row to cast
			boxRowTail = boxRowHead;

			if ( shapeExtents.x == 0.0f )
			{
				// Single column
				boxColumnTail = boxColumnHead;
			}
			else
			{
				// Rasterize shape column
				float columnIntercept = clampedStart.x + nextFractionZ * clampedDelta.x;
				boxColumnTail = (int)floorf( ( columnIntercept - 2.0f * signX * shapeExtents.x ) / scale.x );
			}

			nextFractionZ += deltaAlphaZ;
		}
	}

	return result;
}

bool b3OverlapHeightField( const b3HeightFieldData* shape, b3Transform shapeTransform, const b3ShapeProxy* proxy )
{
	b3Vec3 buffer[B3_MAX_SHAPE_CAST_POINTS];
	b3ShapeProxy localProxy = b3MakeLocalProxy( proxy, shapeTransform, buffer );
	b3AABB aabb = b3ComputeProxyAABB( &localProxy );

	b3Vec3 scale = shape->scale;
	int minRow = (int)floorf( aabb.lowerBound.z / scale.z );
	int maxRow = (int)floorf( aabb.upperBound.z / scale.z );
	int minCol = (int)floorf( aabb.lowerBound.x / scale.x );
	int maxCol = (int)floorf( aabb.upperBound.x / scale.x );

	b3V32 boundsMin = b3LoadV( &aabb.lowerBound.x );
	b3V32 boundsMax = b3LoadV( &aabb.upperBound.x );
	b3V32 boundsCenter = b3MulV( b3_halfV, b3AddV( boundsMin, boundsMax ) );
	b3V32 boundsExtent = b3SubV( boundsMax, boundsCenter );

	b3DistanceInput input;
	input.proxyB = localProxy;
	input.transform = b3Transform_identity;
	input.useRadii = true;

	b3SimplexCache cache = { 0 };

	// Outer loop on rows and inner loop on columns so that triangle indices increase monotonically.
	for ( int row = minRow; row <= maxRow; ++row )
	{
		if ( row < 0 || shape->rowCount - 1 <= row )
		{
			continue;
		}

		for ( int column = minCol; column <= maxCol; ++column )
		{
			if ( column < 0 || shape->columnCount - 1 <= column )
			{
				continue;
			}

			int cellIndex = row * ( shape->columnCount - 1 ) + column;
			B3_ASSERT( cellIndex < ( shape->rowCount - 1 ) * ( shape->columnCount - 1 ) );
			uint8_t material = b3GetHeightFieldMaterialIndices( shape )[cellIndex];
			if ( material == B3_HEIGHT_FIELD_HOLE )
			{
				continue;
			}

			b3Vec3 corners[4];
			b3GetHeightFieldCellCorners( shape, row, column, corners );
			b3Vec3 point11 = corners[0];
			b3Vec3 point12 = corners[1];
			b3Vec3 point21 = corners[2];
			b3Vec3 point22 = corners[3];

			b3V32 v11 = b3LoadV( &point11.x );
			b3V32 v12 = b3LoadV( &point12.x );
			b3V32 v21 = b3LoadV( &point21.x );
			b3V32 v22 = b3LoadV( &point22.x );

			if ( b3TestBoundsTriangleOverlap( boundsCenter, boundsExtent, v11, v21, v12 ) )
			{
				b3Vec3 triangleVertices[] = { point11, point21, point12 };
				input.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };

				// reset the cache
				cache.count = 0;

				// get distance between triangle and query shape
				b3DistanceOutput output = b3ShapeDistance( &input, &cache, NULL, 0 );

				float tolerance = 0.1f * B3_LINEAR_SLOP;
				if ( output.distance < tolerance )
				{
					// overlap detected
					return true;
				}
			}

			if ( b3TestBoundsTriangleOverlap( boundsCenter, boundsExtent, v21, v22, v12 ) )
			{
				b3Vec3 triangleVertices[] = { point22, point12, point21 };
				input.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };

				// reset the cache
				cache.count = 0;

				// get distance between triangle and query shape
				b3DistanceOutput output = b3ShapeDistance( &input, &cache, NULL, 0 );

				float tolerance = 0.1f * B3_LINEAR_SLOP;
				if ( output.distance < tolerance )
				{
					// overlap detected
					return true;
				}
			}
		}
	}

	return false;
}

void b3QueryHeightField( const b3HeightFieldData* heightField, b3AABB bounds, b3MeshQueryFcn* fcn, void* context )
{
	b3Vec3 scale = heightField->scale;

	int minRow = (int)floorf( bounds.lowerBound.z / scale.z );
	int maxRow = (int)floorf( bounds.upperBound.z / scale.z );
	int minCol = (int)floorf( bounds.lowerBound.x / scale.x );
	int maxCol = (int)floorf( bounds.upperBound.x / scale.x );

	// Outer loop on rows and inner loop on columns so that triangle indices
	// increase monotonically.
	for ( int row = minRow; row <= maxRow; ++row )
	{
		if ( row < 0 || heightField->rowCount - 1 <= row )
		{
			continue;
		}

		for ( int column = minCol; column <= maxCol; ++column )
		{
			if ( column < 0 || heightField->columnCount - 1 <= column )
			{
				continue;
			}

			int cellIndex = row * ( heightField->columnCount - 1 ) + column;
			B3_ASSERT( cellIndex < ( heightField->rowCount - 1 ) * ( heightField->columnCount - 1 ) );
			uint8_t material = b3GetHeightFieldMaterialIndices( heightField )[cellIndex];
			if ( material == B3_HEIGHT_FIELD_HOLE )
			{
				continue;
			}

			b3Vec3 corners[4];
			b3GetHeightFieldCellCorners( heightField, row, column, corners );
			b3Vec3 point11 = corners[0];
			b3Vec3 point12 = corners[1];
			b3Vec3 point21 = corners[2];
			b3Vec3 point22 = corners[3];

			// I know the min/max x and z values, but not the min/max heights.
			// This could be done with no branching in SIMD.
			b3AABB cellBound;
			cellBound.lowerBound = b3Min( b3Min( point11, point12 ), b3Min( point21, point22 ) );
			cellBound.upperBound = b3Max( b3Max( point11, point12 ), b3Max( point21, point22 ) );

			if ( b3AABB_Overlaps( bounds, cellBound ) )
			{
				int quadIndex = row * ( heightField->columnCount - 1 ) + column;
				int triangleIndex = 2 * quadIndex;

				if ( heightField->clockwise )
				{
					fcn( point11, point12, point21, triangleIndex, context );
					fcn( point22, point21, point12, triangleIndex + 1, context );
				}
				else
				{
					fcn( point11, point21, point12, triangleIndex, context );
					fcn( point22, point12, point21, triangleIndex + 1, context );
				}
			}
		}
	}
}

int b3CollideMoverAndHeightField( b3PlaneResult* planes, int capacity, const b3HeightFieldData* shape, const b3Capsule* mover )
{
	b3DistanceInput distanceInput = { 0 };
	distanceInput.proxyB = (b3ShapeProxy){ &mover->center1, 2, 0.0f };
	distanceInput.transform = b3Transform_identity;
	distanceInput.useRadii = false;

	b3SimplexCache cache = { 0 };

	float radius = mover->radius;
	b3Vec3 center = b3Lerp( mover->center1, mover->center2, 0.5f );
	b3V32 center1 = b3LoadV( &mover->center1.x );
	b3V32 center2 = b3LoadV( &mover->center2.x );
	b3V32 r = b3SplatV( radius );
	b3V32 boundsMin = b3SubV( b3MinV( center1, center2 ), r );
	b3V32 boundsMax = b3AddV( b3MaxV( center1, center2 ), r );
	b3V32 boundsCenter = b3MulV( b3_halfV, b3AddV( boundsMin, boundsMax ) );
	b3V32 boundsExtent = b3SubV( boundsMax, boundsCenter );

	float localMinX = b3GetXV( boundsMin );
	float localMinZ = b3GetZV( boundsMin );
	float localMaxX = b3GetXV( boundsMax );
	float localMaxZ = b3GetZV( boundsMax );

	b3Vec3 scale = shape->scale;
	int minRow = (int)floorf( localMinZ / scale.z );
	int maxRow = (int)floorf( localMaxZ / scale.z );
	int minCol = (int)floorf( localMinX / scale.x );
	int maxCol = (int)floorf( localMaxX / scale.x );

	bool clockWise = shape->clockwise;

	int planeCount = 0;

	// Outer loop on rows and inner loop on columns so that triangle indices
	// increase monotonically.
	for ( int row = minRow; row <= maxRow; ++row )
	{
		if ( row < 0 || shape->rowCount - 1 <= row )
		{
			continue;
		}

		for ( int column = minCol; column <= maxCol; ++column )
		{
			if ( column < 0 || shape->columnCount - 1 <= column )
			{
				continue;
			}

			int cellIndex = row * ( shape->columnCount - 1 ) + column;
			B3_ASSERT( cellIndex < ( shape->rowCount - 1 ) * ( shape->columnCount - 1 ) );
			uint8_t material = b3GetHeightFieldMaterialIndices( shape )[cellIndex];
			if ( material == B3_HEIGHT_FIELD_HOLE )
			{
				continue;
			}

			b3Vec3 corners[4];
			b3GetHeightFieldCellCorners( shape, row, column, corners );
			b3Vec3 point11 = corners[0];
			b3Vec3 point12 = corners[1];
			b3Vec3 point21 = corners[2];
			b3Vec3 point22 = corners[3];

			if ( clockWise )
			{
				B3_SWAP( point12, point21 );
			}

			b3V32 v11 = b3LoadV( &point11.x );
			b3V32 v12 = b3LoadV( &point12.x );
			b3V32 v21 = b3LoadV( &point21.x );
			b3V32 v22 = b3LoadV( &point22.x );

			bool overlap1 = b3TestBoundsTriangleOverlap( boundsCenter, boundsExtent, v11, v21, v12 );
			if ( overlap1 )
			{
				float signedVolume = b3SignedVolume( point11, point21, point12, center );

				// Front side?
				if ( signedVolume >= 0.0f )
				{
					b3Vec3 triangleVertices[] = { point11, point21, point12 };
					distanceInput.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };

					// reset the cache
					cache.count = 0;

					// get distance between triangle and mover
					b3DistanceOutput distanceOutput = b3ShapeDistance( &distanceInput, &cache, NULL, 0 );

					if ( distanceOutput.distance == 0.0f )
					{
						// deep overlap
					}
					else if ( distanceOutput.distance <= mover->radius )
					{
						int triangleIndex = 2 * cellIndex;
						b3Plane plane = { distanceOutput.normal, mover->radius - distanceOutput.distance };
						planes[planeCount] = (b3PlaneResult){ plane, distanceOutput.pointA, triangleIndex, 0, material };
						planeCount += 1;

						if ( planeCount == capacity )
						{
							return planeCount;
						}
					}
				}
			}

			bool overlap2 = b3TestBoundsTriangleOverlap( boundsCenter, boundsExtent, v21, v22, v12 );
			if ( overlap2 )
			{
				float signedVolume = b3SignedVolume( point22, point12, point21, center );

				// Front side?
				if ( signedVolume >= 0.0f )
				{
					b3Vec3 triangleVertices[] = { point22, point12, point21 };
					distanceInput.proxyA = (b3ShapeProxy){ triangleVertices, 3, 0.0f };

					// reset the cache
					cache.count = 0;

					// get distance between triangle and mover
					b3DistanceOutput distanceOutput = b3ShapeDistance( &distanceInput, &cache, NULL, 0 );

					if ( distanceOutput.distance == 0.0f )
					{
						// deep overlap
					}
					else if ( distanceOutput.distance <= mover->radius )
					{
						int triangleIndex = 2 * cellIndex + 1;
						b3Plane plane = { distanceOutput.normal, mover->radius - distanceOutput.distance };
						planes[planeCount] = (b3PlaneResult){ plane, distanceOutput.pointA, triangleIndex, 0, material };
						planeCount += 1;

						if ( planeCount == capacity )
						{
							return planeCount;
						}
					}
				}
			}
		}
	}

	return planeCount;
}

b3HeightFieldData* b3CreateGrid( int rowCount, int columnCount, b3Vec3 scale, bool makeHoles )
{
	int heightCount = rowCount * columnCount;
	float* heights = (float*)b3Alloc( heightCount * sizeof( float ) );

	for ( int i = 0; i < rowCount; ++i )
	{
		for ( int j = 0; j < columnCount; ++j )
		{
			int k = i * columnCount + j;
			heights[k] = 0.0f;
		}
	}

	int cellCount = ( rowCount - 1 ) * ( columnCount - 1 );
	uint8_t* materialIndices = (uint8_t*)b3Alloc( cellCount * sizeof( uint8_t ) );

	for ( int i = 0; i < rowCount - 1; ++i )
	{
		for ( int j = 0; j < columnCount - 1; ++j )
		{
			int k = i * ( columnCount - 1 ) + j;

			if ( makeHoles && k > 0 && k % 16 == 0 )
			{
				materialIndices[k] = B3_HEIGHT_FIELD_HOLE;
			}
			else
			{
				materialIndices[k] = 0;
			}
		}
	}

	b3HeightFieldDef data = { 0 };
	data.heights = heights;
	data.materialIndices = materialIndices;
	data.scale = scale;
	data.countX = columnCount;
	data.countZ = rowCount;
	data.globalMinimumHeight = -256.0f;
	data.globalMaximumHeight = 256.0f;
	data.clockwiseWinding = false;

	b3HeightFieldData* heightField = b3CreateHeightField( &data );

	b3Free( heights, heightCount * sizeof( float ) );
	b3Free( materialIndices, cellCount * sizeof( uint8_t ) );

	return heightField;
}

b3HeightFieldData* b3CreateWave( int rowCount, int columnCount, b3Vec3 scale, float rowFrequency, float columnFrequency,
								 bool makeHoles )
{
	int heightCount = rowCount * columnCount;
	float* heights = (float*)b3Alloc( heightCount * sizeof( float ) );

	float omegaZ = 2.0f * B3_PI * rowFrequency;
	float omegaX = 2.0f * B3_PI * columnFrequency;

	b3CosSin cs = { 0 };

	for ( int i = 0; i < rowCount; ++i )
	{
		cs = b3ComputeCosSin( omegaZ * i );
		float rowHeight = cs.sine;

		for ( int j = 0; j < columnCount; ++j )
		{
			int k = i * columnCount + j;
			cs = b3ComputeCosSin( omegaX * j );
			float columnHeight = cs.sine;
			heights[k] = rowHeight * columnHeight;
		}
	}

	int cellCount = ( rowCount - 1 ) * ( columnCount - 1 );
	uint8_t* materialIndices = (uint8_t*)b3Alloc( cellCount * sizeof( uint8_t ) );

	for ( int i = 0; i < rowCount - 1; ++i )
	{
		for ( int j = 0; j < columnCount - 1; ++j )
		{
			int k = i * ( columnCount - 1 ) + j;

			if ( makeHoles && k > 0 && k % 16 == 0 )
			{
				materialIndices[k] = B3_HEIGHT_FIELD_HOLE;
			}
			else
			{
				materialIndices[k] = 0;
			}
		}
	}

	b3HeightFieldDef data = { 0 };
	data.heights = heights;
	data.materialIndices = materialIndices;
	data.scale = scale;
	data.countX = columnCount;
	data.countZ = rowCount;
	data.globalMinimumHeight = -256.0f;
	data.globalMaximumHeight = 256.0f;
	data.clockwiseWinding = false;

	b3HeightFieldData* heightField = b3CreateHeightField( &data );

	b3Free( heights, heightCount * sizeof( float ) );
	b3Free( materialIndices, cellCount * sizeof( uint8_t ) );

	return heightField;
}

#ifdef SBOX
// The cooked field uses relative offsets. Give each shape its own mutable copy for terrain edits.
b3HeightFieldData* b3RestoreHeightField( const void* bytes, int size, int resolution, b3Vec3 scale )
{
	if ( !bytes || size < (int)sizeof( b3HeightFieldData ) || resolution < 2 || resolution > 8192 )
		return NULL;

	b3HeightFieldData header;
	memcpy( &header, bytes, sizeof( header ) );
	if ( header.version != B3_HEIGHT_FIELD_VERSION || header.byteCount != size ||
		 header.rowCount != resolution || header.columnCount != resolution || header.hash == 0 ||
		 header.minHeight != 0 || header.maxHeight != UINT16_MAX || header.heightScale != 1 || header.clockwise != 0 ||
		 !b3IsValidVec3( scale ) || scale.x <= 0 || scale.y <= 0 || scale.z <= 0 ||
		 header.scale.x != scale.x || header.scale.y != scale.y || header.scale.z != scale.z ||
		 !b3IsValidAABB( header.aabb ) || header.aabb.lowerBound.x != 0 || header.aabb.lowerBound.z != 0 ||
		 header.aabb.upperBound.x != scale.x * ( resolution - 1 ) || header.aabb.upperBound.z != scale.z * ( resolution - 1 ) ||
		 header.aabb.lowerBound.y < 0 || header.aabb.upperBound.y > scale.y * UINT16_MAX )
		return NULL;

	size_t points = (size_t)resolution * resolution;
	size_t cells = (size_t)( resolution - 1 ) * ( resolution - 1 );
	size_t heights = b3AlignUp8( sizeof( header ) );
	size_t materials = heights + b3AlignUp8( points * sizeof( uint16_t ) );
	size_t flags = materials + b3AlignUp8( cells );
	size_t vertices = flags + b3AlignUp8( 2 * cells );
	if ( heights != (size_t)header.heightsOffset || materials != (size_t)header.materialOffset ||
		 flags != (size_t)header.flagsOffset || vertices != (size_t)header.vertexFlagOffset ||
		 vertices + b3AlignUp8( ( points + 7 ) / 8 ) != (size_t)size )
		return NULL;

	b3HeightFieldData* field = (b3HeightFieldData*)b3Alloc( size );
	if ( !field ) return NULL;
	memcpy( field, bytes, size );
	return field;
}
#endif

void b3DestroyHeightField( b3HeightFieldData* heightField )
{
	b3Free( heightField, heightField->byteCount );
}

void b3DumpHeightData( const b3HeightFieldDef* data, const char* fileName )
{
	FILE* file = NULL;

#if defined( _MSC_VER )
	errno_t e = fopen_s( &file, fileName, "w" );
	if ( e != 0 )
	{
		return;
	}
#else
	file = fopen( fileName, "w" );
	if ( file == NULL )
	{
		return;
	}
#endif

	fprintf( file, "%d %d\n", data->countX, data->countZ );
	fprintf( file, "%.9f %.9f %.9f\n", data->scale.x, data->scale.y, data->scale.z );
	fprintf( file, "%.9f %.9f\n", data->globalMinimumHeight, data->globalMaximumHeight );
	fprintf( file, "%d\n", data->clockwiseWinding );

	int heightCount = data->countX * data->countZ;
	for ( int i = 0; i < heightCount; ++i )
	{
		fprintf( file, "%.9f\n", data->heights[i] );
	}

	int materialCount = ( data->countX - 1 ) * ( data->countZ - 1 );
	for ( int i = 0; i < materialCount; ++i )
	{
		fprintf( file, "%d\n", data->materialIndices[i] );
	}

	fclose( file );
}

#if defined( _MSC_VER )
#define B3_FILE_SCAN fscanf_s
#else
#define B3_FILE_SCAN fscanf
#endif

b3HeightFieldData* b3LoadHeightField( const char* fileName )
{
	FILE* file = NULL;

#if defined( _MSC_VER )
	errno_t e = fopen_s( &file, fileName, "r" );
	if ( e != 0 )
	{
		return NULL;
	}
#else
	file = fopen( fileName, "r" );
	if ( file == NULL )
	{
		return NULL;
	}
#endif

	b3HeightFieldDef data = { 0 };

	// Read dimensions
	if ( B3_FILE_SCAN( file, "%d %d", &data.countX, &data.countZ ) != 2 )
	{
		fclose( file );
		return NULL;
	}

	// Read scale
	if ( B3_FILE_SCAN( file, "%f %f %f", &data.scale.x, &data.scale.y, &data.scale.z ) != 3 )
	{
		fclose( file );
		return NULL;
	}

	// Read global height bounds
	if ( B3_FILE_SCAN( file, "%f %f", &data.globalMinimumHeight, &data.globalMaximumHeight ) != 2 )
	{
		fclose( file );
		return NULL;
	}

	// Read clockwise winding
	int clockwise;
	if ( B3_FILE_SCAN( file, "%d", &clockwise ) != 1 )
	{
		fclose( file );
		return NULL;
	}
	data.clockwiseWinding = clockwise != 0;

	// Allocate and read height data
	int heightCount = data.countX * data.countZ;
	data.heights = (float*)b3Alloc( heightCount * sizeof( float ) );

	for ( int i = 0; i < heightCount; ++i )
	{
		if ( B3_FILE_SCAN( file, "%f", &data.heights[i] ) != 1 )
		{
			b3Free( data.heights, heightCount * sizeof( float ) );
			fclose( file );
			return NULL;
		}
	}

	// Allocate and read material indices
	int materialCount = ( data.countX - 1 ) * ( data.countZ - 1 );
	data.materialIndices = (uint8_t*)b3Alloc( materialCount * sizeof( uint8_t ) );

	for ( int i = 0; i < materialCount; ++i )
	{
		int materialIndex;
		if ( B3_FILE_SCAN( file, "%d", &materialIndex ) != 1 )
		{
			b3Free( data.heights, heightCount * sizeof( float ) );
			b3Free( data.materialIndices, materialCount * sizeof( uint8_t ) );
			fclose( file );
			return NULL;
		}
		data.materialIndices[i] = (uint8_t)materialIndex;
	}

	fclose( file );

	// Create height field from loaded data
	b3HeightFieldData* heightField = b3CreateHeightField( &data );

	// Clean up temporary allocations
	b3Free( data.heights, heightCount * sizeof( float ) );
	b3Free( data.materialIndices, materialCount * sizeof( uint8_t ) );

	return heightField;
}
