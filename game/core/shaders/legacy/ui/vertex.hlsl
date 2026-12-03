// ui/vertex.hlsl: the include name old .shader code uses, kept for it; what it declares is ours, in sbox/ui/vertex.slangh.
#include "sbox/ui/vertex.slangh"
// Old code saw the lighting library through it: ours leaves it out, where no UI vertex stage uses it
#if ( PROGRAM != VFX_PROGRAM_PS )
#include "sbox/lighting.slangh"
#endif
