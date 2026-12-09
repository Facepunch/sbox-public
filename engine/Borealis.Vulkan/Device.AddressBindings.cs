using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

/// <summary>
/// Tracks live and recently freed GPU address ranges for device-loss reports. The driver calls back during
/// <c>vkBind*Memory</c>, so the binding thread can supply the resource name.
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>A GPU address range and the resource bound to it.</summary>
	internal readonly record struct AddressRange( ulong Base, ulong Size, VkObjectType Type, string Name, bool Internal, ulong Frame, long Ticks );

	/// <summary>Buffer tracking needs a larger history because many buffers can be freed during a map change.</summary>
	const int UnboundKept = 8192, UnboundKeptWithBuffers = 131072;

	readonly Dictionary<ulong, AddressRange> boundRanges = new();
	AddressRange[] unboundRanges = new AddressRange[UnboundKept];
	int unboundNext, unboundCount;
	readonly object addressLock = new();

	// Map each allocation to its reported address so freeing the allocation retires its range.
	readonly Dictionary<(ulong Memory, ulong Offset), ulong> placedAt = new();

	// Binding context for synchronous callbacks on this thread.
	[ThreadStatic] static VkObjectType bindingType;
	[ThreadStatic] static string bindingName;
	[ThreadStatic] static ulong bindingMemory, bindingOffset;

	ulong bindingMessenger;

	/// <summary>Whether the driver reports GPU address bindings through VK_EXT_device_address_binding_report.</summary>
	internal bool AddressReports { get; private set; }

	/// <summary>Track buffer addresses explicitly because the driver may report only image bindings.</summary>
	internal bool BufferAddresses
	{
		get => bufferAddresses;
		private set
		{
			bufferAddresses = value;
			if ( value && unboundRanges.Length < UnboundKeptWithBuffers ) unboundRanges = new AddressRange[UnboundKeptWithBuffers];
		}
	}

	bool bufferAddresses;

	void ListenForAddressBindings()
	{
		if ( Instance.vkCreateDebugUtilsMessengerEXT == null )
		{
			AddressReports = false;
			return;
		}

		var info = new VkDebugUtilsMessengerCreateInfoEXT
		{
			sType = VkStructureType.DebugUtilsMessengerCreateInfoExt,
			messageSeverity = Bindings.Vk.SeverityVerbose | Bindings.Vk.SeverityInfo | Bindings.Vk.SeverityWarning | Bindings.Vk.SeverityError,
			messageType = Bindings.Vk.MessageDeviceAddressBinding,
			pfnUserCallback = &DebugCallback,
			pUserData = (void*)GCHandle.ToIntPtr( self ),
		};

		ulong handle;
		if ( Instance.vkCreateDebugUtilsMessengerEXT( Instance.Instance, &info, null, &handle ) == VkResult.Success ) bindingMessenger = handle;
		else AddressReports = false;
	}

	internal readonly ref struct BindingScope( bool set )
	{
		public void Dispose()
		{
			if ( !set ) return;
			bindingType = VkObjectType.Unknown;
			bindingName = null;
		}
	}

	/// <summary>Associate driver callbacks on this thread with the resource until the scope ends.</summary>
	BindingScope BindingMemory( VkObjectType type, string name, in Allocation memory )
	{
		if ( !AddressReports ) return default;
		bindingType = type;
		bindingName = name;
		(bindingMemory, bindingOffset) = (memory.Memory, memory.Offset);
		return new BindingScope( true );
	}

	void NoteBufferAddress( ulong buffer, string name, long size, in Allocation memory )
	{
		var info = new VkBufferDeviceAddressInfo { sType = VkStructureType.BufferDeviceAddressInfo, buffer = buffer };
		var address = Vk.vkGetBufferDeviceAddress( Vk.Device, &info );
		if ( address == 0 ) return;

		var range = new AddressRange( address, (ulong)size, VkObjectType.Buffer, name, false, FrameNumber, Stopwatch.GetTimestamp() );
		lock ( addressLock )
		{
			if ( boundRanges.Remove( address, out var replaced ) ) TakeBack( replaced );
			boundRanges[address] = range;
			placedAt[(memory.Memory, memory.Offset)] = address;
		}
	}

	/// <summary>Free a resource's memory, taking back the range the driver reported (or <see cref="NoteBufferAddress"/> noted) for it.</summary>
	void FreeMemory( in Allocation memory )
	{
		if ( (AddressReports || bufferAddresses) && memory.Block is not null )
		{
			lock ( addressLock )
			{
				if ( placedAt.Remove( (memory.Memory, memory.Offset), out var at ) && boundRanges.Remove( at, out var bound ) ) TakeBack( bound with { Frame = FrameNumber, Ticks = Stopwatch.GetTimestamp() } );
			}
		}

		Allocator.Free( memory );
	}

	/// <summary>Caller holds the address lock.</summary>
	void TakeBack( in AddressRange range )
	{
		unboundRanges[unboundNext] = range;
		unboundNext = (unboundNext + 1) % unboundRanges.Length;
		unboundCount = Math.Min( unboundCount + 1, unboundRanges.Length );
	}

	AddressRange RecentUnbound( int i ) => unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length];

	void NoteAddressBinding( VkDebugUtilsMessengerCallbackDataEXT* data )
	{
		VkDeviceAddressBindingCallbackDataEXT* binding = null;
		for ( var next = (VkBaseStructure*)data->pNext; next != null; next = (VkBaseStructure*)next->pNext )
		{
			if ( next->sType != VkStructureType.DeviceAddressBindingCallbackDataExt ) continue;
			binding = (VkDeviceAddressBindingCallbackDataEXT*)next;
			break;
		}

		if ( binding == null ) return;

		var objects = (VkDebugUtilsObjectNameInfoEXT*)data->pObjects;
		var reported = data->objectCount > 0 && objects != null ? objects[0].objectType : VkObjectType.Unknown;
		var range = new AddressRange( binding->baseAddress, binding->size, bindingName is null ? reported : bindingType, bindingName, (binding->flags & 1) != 0, FrameNumber, Stopwatch.GetTimestamp() );

		lock ( addressLock )
		{
			if ( binding->bindingType == 0 )
			{
				// Reusing an address retires the previous binding even if its release went unreported.
				if ( boundRanges.Remove( range.Base, out var replaced ) ) TakeBack( replaced );
				boundRanges[range.Base] = range;
				if ( bindingName is not null ) placedAt[(bindingMemory, bindingOffset)] = range.Base;
				return;
			}

			if ( boundRanges.Remove( range.Base, out var bound ) ) range = range with { Type = bound.Type, Name = bound.Name };
			TakeBack( range );
		}
	}

	/// <summary>Snapshot of all live bindings.</summary>
	internal AddressRange[] BoundRanges()
	{
		lock ( addressLock ) return [.. boundRanges.Values];
	}

	/// <summary>Find the most recent matching live or retired binding by name.</summary>
	internal AddressRange? AddressRangeOf( string name, bool unbound )
	{
		lock ( addressLock )
		{
			if ( !unbound ) return boundRanges.Values.Where( r => r.Name == name ).OrderByDescending( r => r.Ticks ).Cast<AddressRange?>().FirstOrDefault();
			for ( int i = 0; i < unboundCount; i++ )
			{
				var range = RecentUnbound( i );
				if ( range.Name == name ) return range;
			}

			return null;
		}
	}

	/// <summary>Describe live and recently freed bindings that overlap the fault range, newest first.</summary>
	internal string DescribeAddress( ulong address, ulong precision )
	{
		if ( !AddressReports && !bufferAddresses ) return "no address binding reports (VK_EXT_device_address_binding_report)";

		var end = address + Math.Max( precision, 1 );
		var found = new List<(AddressRange Range, bool Unbound)>();
		lock ( addressLock )
		{
			foreach ( var range in boundRanges.Values )
			{
				if ( range.Base < end && address < range.Base + range.Size ) found.Add( (range, false) );
			}

			for ( int i = 0; i < unboundCount; i++ )
			{
				var range = RecentUnbound( i );
				if ( range.Base < end && address < range.Base + range.Size ) found.Add( (range, true) );
			}
		}

		if ( found.Count == 0 ) return $"in no range bound now or among the last {unboundCount} taken back ({(bufferAddresses ? "buffers included" : "buffers aren't reported: -borealisvulkan-bufferaddresses notes them")}){Nearest( address, end )}";

		var lines = new List<string>();
		foreach ( var (range, unbound) in found.OrderByDescending( f => f.Range.Ticks ).Take( 6 ) ) lines.Add( Describe( range, unbound ) );
		if ( found.Count > 6 ) lines.Add( $"and {found.Count - 6} more" );
		return string.Join( "; ", lines );
	}

	string Describe( in AddressRange range, bool unbound )
	{
		var ago = $"{Stopwatch.GetElapsedTime( range.Ticks ).TotalMilliseconds:F0} ms, {FrameNumber - Math.Min( FrameNumber, range.Frame )} frames ago";
		return $"{range.Type} '{range.Name ?? "unnamed"}'{(range.Internal ? " (the driver's own)" : "")} 0x{range.Base:X}+0x{range.Size:X}, {(unbound ? "taken back" : "bound")} {ago}";
	}

	/// <summary>Find the closest ranges on either side of an unmapped address to help identify out-of-bounds accesses.</summary>
	string Nearest( ulong address, ulong end )
	{
		(AddressRange Range, bool Unbound)? below = null, above = null;
		lock ( addressLock )
		{
			void Consider( in AddressRange range, bool unbound )
			{
				if ( range.Base + range.Size <= address && (below is not { } b || range.Base + range.Size > b.Range.Base + b.Range.Size) ) below = (range, unbound);
				if ( range.Base >= end && (above is not { } a || range.Base < a.Range.Base) ) above = (range, unbound);
			}

			foreach ( var range in boundRanges.Values ) Consider( range, false );
			for ( int i = 0; i < unboundCount; i++ ) Consider( RecentUnbound( i ), true );
		}

		var text = "";
		if ( below is { } under ) text += $"; nearest below ends 0x{address - (under.Range.Base + under.Range.Size):X} bytes before it: {Describe( under.Range, under.Unbound )}";
		if ( above is { } over ) text += $"; nearest above starts 0x{over.Range.Base - end:X} bytes after it: {Describe( over.Range, over.Unbound )}";
		return text;
	}
}
