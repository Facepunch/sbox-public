using System.Collections.Generic;

namespace Sandbox;

internal static partial class Rules
{
	// The runtime reads these by namespace and name from any assembly and turns them into layout, marshalling or type flags
	internal static readonly HashSet<string> ReservedTypeNames =
	[
		"System.SerializableAttribute",
		"System.NonSerializedAttribute",
		"System.ThreadStaticAttribute",
		"System.ContextStaticAttribute",
		"System.Security.AllowPartiallyTrustedCallersAttribute",
		"System.Runtime.CompilerServices.MethodImplAttribute",
		"System.Runtime.CompilerServices.SpecialNameAttribute",
		"System.Runtime.CompilerServices.IsByRefLikeAttribute",
		"System.Runtime.CompilerServices.InlineArrayAttribute",
		"System.Runtime.CompilerServices.UnsafeValueTypeAttribute",
		"System.Runtime.CompilerServices.FixedAddressValueTypeAttribute",
		"System.Runtime.InteropServices.DllImportAttribute",
		"System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute",
		"System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
		"System.Runtime.InteropServices.UnmanagedCallConvAttribute",
		"System.Runtime.InteropServices.SuppressGCTransitionAttribute",
		"System.Runtime.InteropServices.DynamicInterfaceCastableImplementationAttribute",
		"System.Runtime.InteropServices.GuidAttribute",
		"System.Runtime.InteropServices.ComImportAttribute",
		"System.Runtime.InteropServices.InterfaceTypeAttribute",
		"System.Runtime.InteropServices.ClassInterfaceAttribute",
		"System.Runtime.InteropServices.MarshalAsAttribute",
		"System.Runtime.InteropServices.PreserveSigAttribute",
		"System.Runtime.InteropServices.InAttribute",
		"System.Runtime.InteropServices.OutAttribute",
		"System.Runtime.InteropServices.OptionalAttribute",
		"System.Runtime.InteropServices.StructLayoutAttribute",
		"System.Runtime.InteropServices.FieldOffsetAttribute",
		"System.Runtime.InteropServices.TypeLibVersionAttribute",
		"System.Runtime.InteropServices.ComCompatibleVersionAttribute",
		"System.Runtime.InteropServices.TypeIdentifierAttribute",
		"System.Runtime.InteropServices.ComEventInterfaceAttribute",
		"System.Runtime.InteropServices.ImportedFromTypeLibAttribute",
		"System.Runtime.InteropServices.PrimaryInteropAssemblyAttribute",
		"System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeImportAttribute",
	];
}
