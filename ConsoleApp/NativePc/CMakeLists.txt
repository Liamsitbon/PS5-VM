cmake_minimum_required(VERSION 3.18)
project(ps5vm_pc LANGUAGES C)

include(FetchContent)
FetchContent_Declare(tiny386
  GIT_REPOSITORY https://github.com/hchunhui/tiny386.git
  GIT_TAG d74b3a708d84f8598ad92615762168eeb56cd6cc)
FetchContent_MakeAvailable(tiny386)

set(TINY_SOURCES
  i386.c fpu.c i8259.c i8254.c ide.c vga.c vgafont.c i8042.c misc.c
  adlib.c ne2000.c i8257.c sb16.c pcspk.c pc.c pci.c ini.c win32.c)
list(TRANSFORM TINY_SOURCES PREPEND "${tiny386_SOURCE_DIR}/")
add_library(tiny386_objects OBJECT ${TINY_SOURCES})
set_target_properties(tiny386_objects PROPERTIES POSITION_INDEPENDENT_CODE ON C_STANDARD 99)
target_include_directories(tiny386_objects PRIVATE "${tiny386_SOURCE_DIR}")
target_compile_options(tiny386_objects PRIVATE -include "${CMAKE_CURRENT_SOURCE_DIR}/tracked.h")
target_compile_definitions(tiny386_objects PRIVATE I386_ENABLE_FPU I386_ENABLE_MMX
  I386_ENABLE_SSE I386_ENABLE_SSE2 I386_ENABLE_SSE3 NDEBUG)

option(BUILD_SHARED_LIBS "Build a shared library for the Unity native plug-in" ON)
add_library(ps5vm_pc pc_bridge.c $<TARGET_OBJECTS:tiny386_objects>)
set_target_properties(ps5vm_pc PROPERTIES C_STANDARD 99 C_VISIBILITY_PRESET hidden)
target_include_directories(ps5vm_pc PRIVATE "${tiny386_SOURCE_DIR}")
if(UNIX)
  target_link_libraries(ps5vm_pc PRIVATE m)
endif()
