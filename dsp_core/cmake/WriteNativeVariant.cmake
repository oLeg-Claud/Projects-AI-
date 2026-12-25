include("${ROOT}/cmake/NativeSourceFingerprint.cmake")
dspcore_source_fingerprint("${ROOT}" actual_source files)
if(NOT actual_source STREQUAL EXPECTED_SOURCE)
    message(FATAL_ERROR "Native sources changed during build; rerun CMake/build before publishing.")
endif()
file(SHA256 "${DLL}" binary_sha)
# A single line, read both by the managed copy target and the installer:
# variant | paired-build mode | native source SHA-256 | exact DLL SHA-256
file(WRITE "${DLL}.buildinfo" "${VARIANT}|${PAIR_MODE}|${actual_source}|${binary_sha}\n")
