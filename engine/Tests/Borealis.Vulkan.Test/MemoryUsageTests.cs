using Borealis.Vulkan;

namespace BorealisVulkanTests;

[TestClass]
public class MemoryUsageTests : GpuTest
{
	[TestMethod]
	public void CategoriesFollowPhysicalAllocations()
	{
		var bytes = new long[(int)MemoryCategory.Count];
		long Read( MemoryCategory category )
		{
			var heap = Device.GetDeviceLocalUsage( bytes, out _ );
			Assert.IsTrue( heap.DeviceLocal );
			Assert.AreEqual( heap.Used, bytes.Sum() );
			Assert.IsTrue( bytes.All( value => value >= 0 ) );
			Assert.AreEqual( heap.Reserved, heap.Used + heap.CachedEmpty + heap.LiveSlack );
			Assert.IsTrue( heap.LiveSlack >= 0 );
			return bytes[(int)category];
		}

		var targets = Read( MemoryCategory.RenderTargets );
		var culling = Read( MemoryCategory.Culling );
		var image = Device.CreateTexture( TextureInfo.RenderTarget( 256, 256, Format.RGBA8Unorm, name: "Private player name" ) );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 65536, Usage = BufferUsage.Storage, Name = "Borealis GPU-driven cull regions" } );
		var allocation = Device.Get( buffer ).Memory;
		Assert.AreEqual( culling + (long)allocation.Size, Read( MemoryCategory.Culling ) );
		Assert.AreEqual( targets + (long)Device.Get( image ).Memory.Size, Read( MemoryCategory.RenderTargets ) );

		// Registering the owner again must not count the allocation twice.
		Device.Allocator.SetOwner( allocation, buffer.Index | ((ulong)buffer.Generation << 32) );
		Assert.AreEqual( culling + (long)allocation.Size, Read( MemoryCategory.Culling ) );
		Device.Destroy( buffer );
		Device.Destroy( image );
		Assert.AreEqual( culling + (long)allocation.Size, Read( MemoryCategory.Culling ), "Still awaiting retirement" );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( culling, Read( MemoryCategory.Culling ) );
		Assert.AreEqual( targets, Read( MemoryCategory.RenderTargets ) );
	}

	[TestMethod]
	public void SpecificUsesTakePriorityOverGenericFlags()
	{
		Assert.AreEqual( MemoryCategory.Meshlets, Device.CategoryOf( new BufferInfo { Usage = BufferUsage.Index, Name = "Borealis prepass meshlet triangles" } ) );
		Assert.AreEqual( MemoryCategory.Indices, Device.CategoryOf( new BufferInfo { Usage = BufferUsage.Index } ) );
		Assert.AreEqual( MemoryCategory.Shadows, Device.CategoryOf( new TextureInfo { Usage = TextureUsage.DepthTarget, Name = "ShadowPool_2048" } ) );
		Assert.AreEqual( MemoryCategory.Probes, Device.CategoryOf( new TextureInfo { Name = "maps/construct/lightmaps/env_light_probe_volume_42.vtex" } ) );
		Assert.AreEqual( MemoryCategory.Lightmaps, Device.CategoryOf( new TextureInfo { Name = "maps/construct/lightmaps/irradiance.vtex" } ) );
		Assert.AreEqual( MemoryCategory.Terrain, Device.CategoryOf( new TextureInfo { Name = "materials/terrain/ground.vtex" } ) );
		Assert.AreEqual( MemoryCategory.MaterialTextures, Device.CategoryOf( new TextureInfo { Name = "models/nature/leaves.vtex" } ) );
		Assert.AreEqual( MemoryCategory.MaterialTextures, Device.CategoryOf( new TextureInfo { Name = "textures/generated/wall.vtex" } ) );
		Assert.AreEqual( MemoryCategory.OtherTextures, Device.CategoryOf( new TextureInfo() ) );
	}
}
