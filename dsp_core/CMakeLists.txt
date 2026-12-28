cmake_minimum_required(VERSION 3.16)
project(DspCore VERSION 1.0.0 LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

option(DSPCORE_ENABLE_AVX2 "Build optional AVX2/FMA DLL on Windows x64 (optimize native library elsewhere)" ON)
option(DSPCORE_BUILD_TESTS "Build DspCore C++ unit test suite" ON)

set(DSPCORE_WINDOWS_X64 OFF)
if(WIN32 AND CMAKE_SIZEOF_VOID_P EQUAL 8)
    if(CMAKE_GENERATOR_PLATFORM STREQUAL "x64" OR
       (NOT CMAKE_GENERATOR_PLATFORM AND CMAKE_SYSTEM_PROCESSOR MATCHES "^(x86_64|AMD64|amd64)$"))
        set(DSPCORE_WINDOWS_X64 ON)
    endif()
endif()

set(DSPCORE_SOURCES
    src/uso_source.cpp
    src/fir_resampler.cpp
    src/correlator.cpp
    src/frame_decoder.cpp
    src/azimuth_corrector.cpp
    src/measurement_history.cpp
    src/rm_context_decoder.cpp
    src/sp_accumulator.cpp
    src/dsp_core_api.cpp
)

# Both variants link exactly the same implementation with different ISA flags.
# On Windows x64 the public DspCore.dll name is ALWAYS the portable baseline.
function(dspcore_apply_common_flags target_name enable_avx2)
    if(MSVC)
        target_compile_options(${target_name} PRIVATE /W4)
        if(enable_avx2)
            target_compile_options(${target_name} PRIVATE /arch:AVX2)
        elseif(DSPCORE_WINDOWS_X64)
            target_compile_options(${target_name} PRIVATE /arch:SSE2)
        endif()
    else()
        target_compile_options(${target_name} PRIVATE -Wall -Wextra -Wpedantic)
        if(enable_avx2 AND (CMAKE_SYSTEM_PROCESSOR MATCHES "x86_64|AMD64|amd64"))
            target_compile_options(${target_name} PRIVATE -mavx2 -mfma)
        elseif(DSPCORE_WINDOWS_X64)
            target_compile_options(${target_name} PRIVATE -mno-avx -mno-avx2 -mno-fma)
        endif()
    endif()
endfunction()

if(NOT WIN32)
    find_package(Threads REQUIRED)
endif()

if(DSPCORE_WINDOWS_X64)
    include(cmake/NativeSourceFingerprint.cmake)
    dspcore_source_fingerprint("${CMAKE_CURRENT_SOURCE_DIR}" DSPCORE_SOURCE_SHA DSPCORE_FINGERPRINT_INPUTS)
    # Reconfigure and regenerate the guard header whenever an implementation/header/build script changes.
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS ${DSPCORE_FINGERPRINT_INPUTS})
    set(DSPCORE_PAIR_MODE "standalone")
    if(DSPCORE_ENABLE_AVX2)
        set(DSPCORE_PAIR_MODE "dual")
    endif()
    configure_file(cmake/NativeRevision.hpp.in ${CMAKE_CURRENT_BINARY_DIR}/generated/NativeRevision.hpp @ONLY)
endif()

function(dspcore_add_library target_name output_name enable_avx2)
    add_library(${target_name} SHARED ${DSPCORE_SOURCES})
    target_include_directories(${target_name}
        PUBLIC $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    target_compile_definitions(${target_name} PRIVATE DSPCORE_EXPORTS)
    dspcore_apply_common_flags(${target_name} ${enable_avx2})
    if(WIN32)
        target_link_libraries(${target_name} PRIVATE advapi32)
    else()
        target_link_libraries(${target_name} PRIVATE Threads::Threads)
    endif()
    if(NOT MSVC)
        target_compile_options(${target_name} PRIVATE -fvisibility=hidden)
    endif()

    set_target_properties(${target_name} PROPERTIES
        OUTPUT_NAME "${output_name}"
        WINDOWS_EXPORT_ALL_SYMBOLS OFF
    )

    if(DSPCORE_WINDOWS_X64)
        target_sources(${target_name} PRIVATE cmake/NativeVariantGuard.cpp)
        target_include_directories(${target_name} PRIVATE ${CMAKE_CURRENT_BINARY_DIR}/generated)
        if(enable_avx2)
            target_compile_definitions(${target_name} PRIVATE DSPCORE_VARIANT_AVX2=1)
            set(variant "avx2")
        else()
            target_compile_definitions(${target_name} PRIVATE DSPCORE_VARIANT_AVX2=0)
            set(variant "baseline")
        endif()
        add_custom_command(TARGET ${target_name} POST_BUILD
            COMMAND ${CMAKE_COMMAND}
                "-DDLL=$<TARGET_FILE:${target_name}>"
                "-DROOT=${CMAKE_CURRENT_SOURCE_DIR}"
                "-DVARIANT=${variant}"
                "-DPAIR_MODE=${DSPCORE_PAIR_MODE}"
                "-DEXPECTED_SOURCE=${DSPCORE_SOURCE_SHA}"
                -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/WriteNativeVariant.cmake"
            VERBATIM
        )
    endif()
endfunction()

set(DSPCORE_PRIMARY_AVX2 ${DSPCORE_ENABLE_AVX2})
if(DSPCORE_WINDOWS_X64)
    set(DSPCORE_PRIMARY_AVX2 OFF)
endif()
dspcore_add_library(DspCore DspCore ${DSPCORE_PRIMARY_AVX2})

if(DSPCORE_WINDOWS_X64 AND DSPCORE_ENABLE_AVX2)
    dspcore_add_library(DspCoreAvx2 DspCore.Avx2 ON)
elseif(DSPCORE_WINDOWS_X64)
    # A previous dual build in this very output directory must not leave an
    # apparently usable optimized DLL when the optional target is disabled.
    add_custom_command(TARGET DspCore POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E remove -f
            "$<TARGET_FILE_DIR:DspCore>/DspCore.Avx2.dll"
            "$<TARGET_FILE_DIR:DspCore>/DspCore.Avx2.dll.buildinfo"
        VERBATIM
    )
endif()

function(dspcore_add_unit_test target_name lib_name enable_avx2)
    add_executable(${target_name}
        tests/test_dsp_core.cpp
        src/fir_resampler.cpp
        src/correlator.cpp
        src/frame_decoder.cpp
        src/azimuth_corrector.cpp
        src/sp_accumulator.cpp
    )
    dspcore_apply_common_flags(${target_name} ${enable_avx2})
    target_link_libraries(${target_name} PRIVATE ${lib_name})
    target_include_directories(${target_name} PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    target_compile_definitions(${target_name} PRIVATE DSP_TEST_FIXTURES="${CMAKE_CURRENT_SOURCE_DIR}/tests/fixtures")
endfunction()

if(DSPCORE_BUILD_TESTS)
    enable_testing()
    dspcore_add_unit_test(test_dsp_core DspCore ${DSPCORE_PRIMARY_AVX2})
    add_test(NAME DspCoreUnitTests COMMAND test_dsp_core)

    # Build the same suite against the optional AVX2 DLL. Never register this
    # executable in unconditional CTest: a non-AVX2/FMA host can build a release.
    if(TARGET DspCoreAvx2)
        dspcore_add_unit_test(test_dsp_core_avx2 DspCoreAvx2 ON)
    endif()

    add_executable(test_v2_receiver tests/test_v2_receiver.cpp)
    dspcore_apply_common_flags(test_v2_receiver ${DSPCORE_PRIMARY_AVX2})
    target_include_directories(test_v2_receiver PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src)
    add_test(NAME V2ReceiverTests COMMAND test_v2_receiver)

    add_executable(test_dsp_lifecycle
        tests/test_dsp_lifecycle.cpp
        ${DSPCORE_SOURCES}
    )
    dspcore_apply_common_flags(test_dsp_lifecycle ${DSPCORE_PRIMARY_AVX2})
    target_compile_definitions(test_dsp_lifecycle PRIVATE
        DSPCORE_EXPORTS
        DSPCORE_TEST_MOCK_SOURCE=1
        DSP_TEST_FIXTURES="${CMAKE_CURRENT_SOURCE_DIR}/tests/fixtures"
    )
    target_include_directories(test_dsp_lifecycle PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    if(WIN32)
        target_link_libraries(test_dsp_lifecycle PRIVATE advapi32)
    else()
        target_link_libraries(test_dsp_lifecycle PRIVATE Threads::Threads)
    endif()
    add_test(NAME DspCoreLifecycleTests COMMAND test_dsp_lifecycle)

    add_executable(test_azimuth_correction
        tests/test_azimuth_correction.cpp
        src/fir_resampler.cpp
        src/correlator.cpp
        src/frame_decoder.cpp
        src/azimuth_corrector.cpp
        src/sp_accumulator.cpp
    )
    dspcore_apply_common_flags(test_azimuth_correction ${DSPCORE_PRIMARY_AVX2})
    target_link_libraries(test_azimuth_correction PRIVATE DspCore)
    target_include_directories(test_azimuth_correction PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    add_test(NAME AzimuthCorrectionTests COMMAND test_azimuth_correction)

    add_executable(test_rm_context_decoding
        tests/test_rm_context_decoding.cpp
        src/fir_resampler.cpp
        src/correlator.cpp
        src/frame_decoder.cpp
        src/azimuth_corrector.cpp
        src/measurement_history.cpp
        src/rm_context_decoder.cpp
        src/sp_accumulator.cpp
    )
    dspcore_apply_common_flags(test_rm_context_decoding ${DSPCORE_PRIMARY_AVX2})
    target_link_libraries(test_rm_context_decoding PRIVATE DspCore)
    target_include_directories(test_rm_context_decoding PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    add_test(NAME RmContextDecodingTests COMMAND test_rm_context_decoding)

    add_executable(sp_experiment_bench
        tests/sp_experiment_bench.cpp
        src/correlator.cpp
        src/fir_resampler.cpp
    )
    dspcore_apply_common_flags(sp_experiment_bench ${DSPCORE_PRIMARY_AVX2})
    target_include_directories(sp_experiment_bench PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    target_compile_definitions(sp_experiment_bench PRIVATE DSP_TEST_FIXTURES="${CMAKE_CURRENT_SOURCE_DIR}/tests/fixtures")
endif()
