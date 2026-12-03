// ui/pixel.hlsl: the include name old .shader code uses, kept for it; what it declares is ours, in sbox/ui/pixel.slangh.
#include "sbox/ui/pixel.slangh"
// Old code saw the lighting library through it: ours includes it for world panels alone
#if ( PROGRAM != VFX_PROGRAM_VS )
#include "sbox/lighting.slangh"
#endif
