cmake_minimum_required(VERSION 3.16)
project(pflow-capsule-x11 C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

find_package(PkgConfig QUIET)

add_executable(pflow-capsule-x11-tests tests.c)
target_compile_options(pflow-capsule-x11-tests PRIVATE -Wall -Wextra -Werror -ffile-prefix-map=${CMAKE_SOURCE_DIR}=/_)
target_link_libraries(pflow-capsule-x11-tests PRIVATE m)

if(PkgConfig_FOUND)
    pkg_check_modules(X11_CAPSULE QUIET x11 cairo)
endif()

if(X11_CAPSULE_FOUND)
    add_executable(pflow-capsule-x11 main.c)
    target_include_directories(pflow-capsule-x11 PRIVATE ${X11_CAPSULE_INCLUDE_DIRS})
    target_compile_options(pflow-capsule-x11 PRIVATE -Wall -Wextra -Werror -O2 -ffile-prefix-map=${CMAKE_SOURCE_DIR}=/_)
    target_link_libraries(pflow-capsule-x11 PRIVATE ${X11_CAPSULE_LIBRARIES} m)
endif()
