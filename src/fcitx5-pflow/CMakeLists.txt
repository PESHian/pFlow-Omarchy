cmake_minimum_required(VERSION 3.16)
project(fcitx5-pflow LANGUAGES C CXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

get_filename_component(PFLOW_SRC_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)
set(PFLOW_IME_PROTOCOL_DIR "${PFLOW_SRC_ROOT}/pflow-ime-protocol")
set(PFLOW_IME_PROTOCOL_SRC "${PFLOW_IME_PROTOCOL_DIR}/pflow_ime_protocol.c")

find_package(Fcitx5Core REQUIRED)

add_library(pflow MODULE pflow.cpp ${PFLOW_IME_PROTOCOL_SRC})
set_target_properties(pflow PROPERTIES PREFIX "")
target_include_directories(pflow PRIVATE ${PFLOW_IME_PROTOCOL_DIR})
target_compile_options(pflow PRIVATE
    -Wall -Wextra -Werror
    -ffile-prefix-map=${PFLOW_SRC_ROOT}=/_
)
target_link_libraries(pflow PRIVATE Fcitx5::Core)

install(TARGETS pflow DESTINATION "${FCITX_INSTALL_ADDONDIR}")
install(FILES pflow.conf DESTINATION "${FCITX_INSTALL_PKGDATADIR}/addon")
