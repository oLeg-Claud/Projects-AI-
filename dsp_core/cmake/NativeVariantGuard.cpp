#include "NativeRevision.hpp"

#if !defined(DSPCORE_VARIANT_AVX2)
#error Missing Windows x64 native variant selection.
#elif DSPCORE_VARIANT_AVX2
#if !defined(__AVX2__)
#error Optimized target is missing AVX2 compiler flags.
#endif
#if !defined(_MSC_VER) && !defined(__FMA__)
#error Optimized target is missing FMA compiler flags.
#endif
#else
#if defined(__AVX__) || defined(__AVX2__) || defined(__FMA__)
#error Baseline DspCore.dll must not be built with AVX/FMA enabled.
#endif
#endif

static_assert(sizeof(DSPCORE_NATIVE_SOURCE_SHA) == 65, "Missing source fingerprint");
static_assert(sizeof(DSPCORE_NATIVE_PAIR_MODE) > 1, "Missing pair mode");
