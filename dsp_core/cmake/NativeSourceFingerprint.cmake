# Reproducible digest of the complete native implementation and build configuration.
# Paths are slash-separated and sorted ordinally; SHA256 values are lowercase.
function(dspcore_source_fingerprint ROOT OUT_HASH OUT_FILES)
    file(GLOB_RECURSE rel LIST_DIRECTORIES false RELATIVE "${ROOT}"
        "${ROOT}/src/*" "${ROOT}/include/*" "${ROOT}/cmake/*")
    list(APPEND rel "CMakeLists.txt")
    list(SORT rel)
    set(material "")
    set(files "")
    foreach(path IN LISTS rel)
        set(full "${ROOT}/${path}")
        file(SHA256 "${full}" sha)
        string(APPEND material "${path}|${sha}\n")
        list(APPEND files "${full}")
    endforeach()
    string(SHA256 digest "${material}")
    set(${OUT_HASH} "${digest}" PARENT_SCOPE)
    set(${OUT_FILES} "${files}" PARENT_SCOPE)
endfunction()
