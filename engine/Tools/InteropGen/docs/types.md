# Argument types and flags

Every parameter, return value and variable in a def has a type. A type is either one of the
built-ins below, or a name resolved against the def's declared classes, structs, enums, pointers
and delegates.

## Built-in types

Built-ins are `Arg` subclasses in `Arguments/`, registered in the built-in factory table (matching is
case-insensitive).

| .def type | C# | C++ | Notes |
|-----------|----|-----|-------|
| `void` | `void` | `void` | Return type only. |
| `bool` | `bool` | `bool` | Crosses the boundary as `int` (0/1). |
| `byte` | `byte` | `unsigned char` | |
| `ushort` | `ushort` | `unsigned short` | |
| `int` | `int` | `int` | |
| `uint` | `uint` | `unsigned int` | |
| `long` | `long` | `int64` | |
| `ulong` | `ulong` | `uint64` | |
| `float` | `float` | `float` | |
| `double` | `double` | `double` | |
| `intptr`, `void*` | `IntPtr` | `void*` | Raw pointer. |
| `string` | `string` | `const char*` or `InteropString` return | UTF-8. Native methods return a byte range with its length and ownership. |
| `byte[]` native method parameter | `ReadOnlySpan<byte>` | `InteropBytes` | Accepts a whole array or a slice. Generated code pins that range and supplies its byte length for the call. A Qt method receives an owning `QByteArray` copy. |
| `byte[]`, `ulong[]` return | `byte[]`, `ulong[]` | `InteropBytes` | A native snapshot copied directly into the final managed element type. |
| `stringtoken` | `Sandbox.StringToken` | `uint32` | Built native-side with `StringTokenFromHashCode`. |

Qt types, used by the tools defs:

| .def type | C# | C++ |
|-----------|----|-----|
| `qstring` parameter | `string` | `QString` (pinned UTF-16 input) |
| `qicon` | `string` | resolved with `FindOrCreateQIcon` |
| `qreal` | `float` | `qreal` |
| `qpoint`, `qpointf` | `Vector3` | `QPoint` / `QPointF` |
| `QPointF[]` native method parameter | `ReadOnlySpan<Vector2>` | `QPolygonF` |
| `qsize`, `qsizef` | `Vector3` | `QSize` / `QSizeF` |
| `qcolor` | `Color32` | `QColor` |
| `qrect`, `qrectf` | `QRectF` | `QRectF` |

Native glue returning text declares `InteropString`. Glue returning binary data declares `InteropBytes`. The generated C++ thunk rejects a mismatched return type at compile time.

For a native `string` return, write `return text;`. The thunk converts C strings, engine strings, `std::string` and `QString` while their storage is alive. Returning a local `CBufferString` transfers its allocation when available. Returning a field or a reference copies the text.

A managed callback returning `string` gives the native caller an owning `CUtlString`. A later callback can run while the caller still holds the previous result.

For a `byte[]` result, use `InteropBytes::Copy( data, size )` or write directly into `InteropBytes::Allocate( size )`. On a failed write, call `Free()` before returning `{}`. A default result represents null and `Allocate( 0 )` represents an empty value. The generated managed wrapper releases owned storage in a `finally` block.

Use `InteropBytes::TakeBuffer( buffer )` to transfer a local `CUtlBuffer`'s storage.

## Resolving everything else

Any other type name is looked up, in order:

1. a declared **class** by managed name with namespace, then by short managed name
2. a declared **struct/enum/pointer** by managed name (with or without namespace), then native name
3. a declared **delegate**

An unknown type fails the build with `Unknown Type <name>`.

How a resolved type crosses the boundary depends on what it is:

- **native class** - the raw native pointer (`IntPtr` in C#). `[Handle:...]` classes cross as a
  handle id, `[ResourceHandle:...]` classes as a strong-handle pointer.
- **managed class** - a uint object id, resolved through `Sandbox.InteropSystem`.
- **struct** - by pointer if 8+ bytes, by value if marked `[small]`.
- **enum** - as a 64-bit integer, cast on both sides.
- **pointer** - as an opaque `IntPtr`.
- **delegate** - as an `IntPtr`, converted native-side with `FunctionPointerToDelegate<T>`.

## Parameter flags

Flags are written before the type:

```
void GetEngineSwapChainSize( out int w, out int h );
void SetTonemapParameters( ref SceneTonemapParameters_t pParams );
bool ConvertImageFormat( CastTo[uint8*] void* src, ... );
```

| Flag | Sides | Meaning |
|------|-------|---------|
| `out` | C# `out` param | Passed to native as a pointer to write through. `out string` takes no additional modifiers. The native producer writes an InteropString and managed decodes and releases it after the call. |
| `ref` | C# `ref` param | Passed as a pointer, readable and writable. |
| `asref` | returns and managed callback parameters | The wrapper returns `ref T` - a managed ref into native memory (`Unsafe.AsRef`). |
| `cref` | native side | The native method wants a reference (`T&`): the thunk dereferences the incoming pointer, and outgoing calls pass `&value`. |
| `cast` | native side | Cast the value to the parameter's native type when passing it. |
| `CastTo[X]` | native side | Cast the incoming value to the exact native type `X` before use - for types managed doesn't model (e.g. `CastTo[CKV3MemberName] string key`). |
| `stable` | `string` returns | Borrows a `const char*` that stays valid until managed has decoded it, such as an interned name. Locals in an inline body are destroyed before this copy. |

## Arrays

- Except for `byte[]` and `QPointF[]` inputs to native methods, a `type[] name` parameter passes a raw pointer to the first element (`type*` on both sides). The caller
  guarantees the length by convention (usually a separate count parameter).

Native methods can fill an `out T[]` snapshot of a scalar or shared value struct through an `InteropBytes*`. Supply bytes in the managed element layout. Managed copies each result and releases owned storage even if copying another output fails.
