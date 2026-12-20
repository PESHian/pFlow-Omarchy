cmake_minimum_required(VERSION 3.16)
project(ibus-pflow C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

get_filename_component(PFLOW_SRC_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)
set(PFLOW_IME_PROTOCOL_DIR "${PFLOW_SRC_ROOT}/pflow-ime-protocol")
set(PFLOW_IME_PROTOCOL_SRC "${PFLOW_IME_PROTOCOL_DIR}/pflow_ime_protocol.c")
set(PFLOW_GNOME_RESTORE_SRC "${PFLOW_IME_PROTOCOL_DIR}/gnome_restore.c")

find_package(PkgConfig REQUIRED)
pkg_check_modules(GIO REQUIRED IMPORTED_TARGET gio-2.0)
link_libraries(PkgConfig::GIO)

add_compile_options(
    -Wall -Wextra -Werror
    -ffile-prefix-map=${PFLOW_SRC_ROOT}=/_
)

add_executable(ibus-pflow-tests tests.c ${PFLOW_IME_PROTOCOL_SRC} ${PFLOW_GNOME_RESTORE_SRC})
target_include_directories(ibus-pflow-tests PRIVATE ${PFLOW_IME_PROTOCOL_DIR})

add_executable(pflow-gnome-restore restore_main.c ${PFLOW_IME_PROTOCOL_SRC} ${PFLOW_GNOME_RESTORE_SRC})
target_include_directories(pflow-gnome-restore PRIVATE ${PFLOW_IME_PROTOCOL_DIR})
install(TARGETS pflow-gnome-restore RUNTIME DESTINATION lib/pflow)

option(BUILD_IBUS_ENGINE "Build the IBus engine executable" ON)
if(BUILD_IBUS_ENGINE)
    pkg_check_modules(IBUS REQUIRED ibus-1.0 glib-2.0)

    add_executable(ibus-engine-pflow main.c)
    add_executable(ibus-fragment-test fragment_test.c)
    foreach(target ibus-engine-pflow ibus-fragment-test)
        target_sources(${target} PRIVATE ${PFLOW_IME_PROTOCOL_SRC} ${PFLOW_GNOME_RESTORE_SRC})
        target_include_directories(${target} PRIVATE ${PFLOW_IME_PROTOCOL_DIR} ${IBUS_INCLUDE_DIRS})
        target_link_libraries(${target} PRIVATE ${IBUS_LIBRARIES})
        target_compile_options(${target} PRIVATE ${IBUS_CFLAGS_OTHER})
    endforeach()
    enable_testing()
    add_test(NAME interrupted-commit COMMAND ibus-fragment-test)

    install(TARGETS ibus-engine-pflow RUNTIME DESTINATION lib/pflow)
    install(FILES pflow.xml DESTINATION share/ibus/component)
endif()
