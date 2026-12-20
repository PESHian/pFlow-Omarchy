cmake_minimum_required(VERSION 3.16)
project(pflow-wl-helper C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

add_executable(pflow-wl-helper-tests tests.c)
target_compile_options(pflow-wl-helper-tests PRIVATE
    -Wall -Wextra -Werror
    -fstack-protector-strong
    -ffile-prefix-map=${CMAKE_SOURCE_DIR}=/_
)

option(BUILD_WL_HELPER "Build the Wayland clipboard/paste helper binary" ON)
if(BUILD_WL_HELPER)
    find_package(PkgConfig REQUIRED)
    pkg_check_modules(WAYLAND_CLIENT REQUIRED wayland-client)
    find_program(WAYLAND_SCANNER wayland-scanner REQUIRED)

    set(PROTO_DIR "${CMAKE_CURRENT_SOURCE_DIR}/protocols")
    set(GEN_DIR "${CMAKE_CURRENT_BINARY_DIR}/generated")
    file(MAKE_DIRECTORY "${GEN_DIR}")

    function(gen_wayland_protocol xml_name base_name)
        set(xml_file "${PROTO_DIR}/${xml_name}")
        set(hdr_file "${GEN_DIR}/${base_name}-client-protocol.h")
        set(src_file "${GEN_DIR}/${base_name}-protocol.c")
        add_custom_command(
            OUTPUT "${hdr_file}"
            COMMAND "${WAYLAND_SCANNER}" client-header "${xml_file}" "${hdr_file}"
            DEPENDS "${xml_file}"
        )
        add_custom_command(
            OUTPUT "${src_file}"
            COMMAND "${WAYLAND_SCANNER}" private-code "${xml_file}" "${src_file}"
            DEPENDS "${xml_file}"
        )
    endfunction()

    gen_wayland_protocol("wlr-data-control-unstable-v1.xml" "wlr-data-control-unstable-v1")
    gen_wayland_protocol("virtual-keyboard-unstable-v1.xml" "virtual-keyboard-unstable-v1")

    add_executable(pflow-wl-helper
        main.c
        "${GEN_DIR}/wlr-data-control-unstable-v1-protocol.c"
        "${GEN_DIR}/wlr-data-control-unstable-v1-client-protocol.h"
        "${GEN_DIR}/virtual-keyboard-unstable-v1-protocol.c"
        "${GEN_DIR}/virtual-keyboard-unstable-v1-client-protocol.h"
    )

    target_include_directories(pflow-wl-helper PRIVATE "${GEN_DIR}" ${WAYLAND_CLIENT_INCLUDE_DIRS})
    target_link_libraries(pflow-wl-helper PRIVATE ${WAYLAND_CLIENT_LIBRARIES})
    target_compile_options(pflow-wl-helper PRIVATE
        -Wall -Wextra -Werror
        -fstack-protector-strong
        -ffile-prefix-map=${CMAKE_SOURCE_DIR}=/_
    )

    install(TARGETS pflow-wl-helper RUNTIME DESTINATION lib/pflow)
endif()
