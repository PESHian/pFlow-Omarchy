cmake_minimum_required(VERSION 3.16)
project(pflow-keyd C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

add_compile_options(
    -Wall -Wextra -Werror
    -fstack-protector-strong
    -ffile-prefix-map=${CMAKE_SOURCE_DIR}=/_
)

add_executable(pflow-keyd main.c keyd_core.c)
add_executable(pflow-keyd-tests tests.c main.c keyd_core.c)
target_compile_definitions(pflow-keyd-tests PRIVATE PFLOW_KEYD_UNIT_TEST=1)
add_executable(pflow-keyd-test-daemon main.c keyd_core.c)
target_compile_definitions(pflow-keyd-test-daemon PRIVATE PFLOW_KEYD_TEST_BUILD=1)

install(TARGETS pflow-keyd RUNTIME DESTINATION lib/pflow)
install(FILES pflow-keyd.service DESTINATION lib/systemd/system)
install(FILES sysusers-pflow.conf DESTINATION lib/sysusers.d RENAME pflow.conf)
