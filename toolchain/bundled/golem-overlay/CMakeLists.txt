cmake_minimum_required(VERSION 3.22)
project(golem_overlay LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

option(GOLEM_OVERLAY_BUILD_IMGUI "Compile Dear ImGui core into golem_overlay_imgui" ON)
option(GOLEM_OVERLAY_BUILD_PREVIEW "Build standalone GolemOverlayPreview sandbox executable" ON)

get_filename_component(_go_toolchain_root "${CMAKE_CURRENT_SOURCE_DIR}/../.." ABSOLUTE)
set(GOLEM_IMGUI_DIR "${_go_toolchain_root}/n64/rt64/src/contrib/imgui" CACHE PATH "Path to Dear ImGui sources")

if(EXISTS "${_go_toolchain_root}/shared/sdl2/x86_64-w64-mingw32/include/SDL2/SDL.h")
    set(_go_default_sdl2 "${_go_toolchain_root}/shared/sdl2/x86_64-w64-mingw32")
else()
    set(_go_default_sdl2 "${_go_toolchain_root}/pc/sdl2/x86_64-w64-mingw32")
endif()
set(GOLEM_SDL2_ROOT "${_go_default_sdl2}" CACHE PATH "Path to MinGW SDL2 prefix")

if(GOLEM_OVERLAY_BUILD_IMGUI)
    add_library(golem_overlay_imgui STATIC
        "${GOLEM_IMGUI_DIR}/imgui.cpp"
        "${GOLEM_IMGUI_DIR}/imgui_draw.cpp"
        "${GOLEM_IMGUI_DIR}/imgui_tables.cpp"
        "${GOLEM_IMGUI_DIR}/imgui_widgets.cpp"
        "${GOLEM_IMGUI_DIR}/backends/imgui_impl_sdl2.cpp"
        "${GOLEM_IMGUI_DIR}/backends/imgui_impl_sdlrenderer2.cpp"
    )
    target_include_directories(golem_overlay_imgui PUBLIC
        "${GOLEM_IMGUI_DIR}"
        "${GOLEM_IMGUI_DIR}/backends"
    )
    if(WIN32)
        target_include_directories(golem_overlay_imgui PUBLIC
            "${GOLEM_SDL2_ROOT}/include"
            "${GOLEM_SDL2_ROOT}/include/SDL2"
        )
    else()
        find_package(SDL2 REQUIRED)
        target_link_libraries(golem_overlay_imgui PUBLIC SDL2::SDL2)
    endif()
    target_compile_definitions(golem_overlay_imgui PUBLIC SDL_MAIN_HANDLED)
    target_compile_options(golem_overlay_imgui PRIVATE -O2 -Wno-deprecated-declarations)
endif()

add_library(golem_overlay STATIC
    src/golem_overlay.cpp
    src/golem_overlay_pages.cpp
    src/golem_overlay_theme.cpp
    src/golem_platform_dialogs.cpp
)
target_include_directories(golem_overlay PUBLIC
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
    "${GOLEM_IMGUI_DIR}"
)
if(WIN32)
    target_include_directories(golem_overlay PUBLIC
        "${GOLEM_SDL2_ROOT}/include"
        "${GOLEM_SDL2_ROOT}/include/SDL2"
    )
    target_link_libraries(golem_overlay PUBLIC comdlg32 shell32 user32 gdi32)
else()
    find_package(SDL2 REQUIRED)
    target_link_libraries(golem_overlay PUBLIC SDL2::SDL2)
endif()
target_compile_options(golem_overlay PRIVATE -O2 -Wall -Wextra -Wno-unused-parameter -Wno-missing-field-initializers)
if(GOLEM_OVERLAY_BUILD_IMGUI)
    target_link_libraries(golem_overlay PUBLIC golem_overlay_imgui)
endif()

set(GOLEM_APP_ICON "" CACHE FILEPATH "Optional per-game .ico path overriding golem.ico")

if(WIN32)
    set(_go_app_icon_ico "")
    foreach(_go_cand IN ITEMS
        "${GOLEM_APP_ICON}"
        "${CMAKE_SOURCE_DIR}/assets/app_icon.ico"
        "${CMAKE_SOURCE_DIR}/assets/scale_head.ico"
        "${CMAKE_SOURCE_DIR}/res/app_icon.ico"
        "${CMAKE_SOURCE_DIR}/port/assets/app_icon.ico"
        "${CMAKE_SOURCE_DIR}/app_icon.ico"
        "${CMAKE_CURRENT_SOURCE_DIR}/assets/golem.ico"
    )
        if(_go_cand AND EXISTS "${_go_cand}")
            set(_go_app_icon_ico "${_go_cand}")
            break()
        endif()
    endforeach()

    if(_go_app_icon_ico)
        get_filename_component(_go_cc_dir "${CMAKE_CXX_COMPILER}" DIRECTORY)
        if(CMAKE_RC_COMPILER AND EXISTS "${CMAKE_RC_COMPILER}")
            set(_go_windres "${CMAKE_RC_COMPILER}")
        elseif(EXISTS "${_go_cc_dir}/windres.exe")
            set(_go_windres "${_go_cc_dir}/windres.exe")
        elseif(EXISTS "${_go_toolchain_root}/shared/llvm-mingw/bin/windres.exe")
            set(_go_windres "${_go_toolchain_root}/shared/llvm-mingw/bin/windres.exe")
        else()
            find_program(_go_windres NAMES llvm-windres windres)
        endif()
        if(_go_windres)
            message(STATUS "[golem-overlay] App icon: ${_go_app_icon_ico}")
            set(_go_icon_rc "${CMAKE_CURRENT_BINARY_DIR}/golem_app_icon.rc")
            set(_go_icon_staged "${CMAKE_CURRENT_BINARY_DIR}/app_icon.ico")
            set(_go_icon_obj "${CMAKE_CURRENT_BINARY_DIR}/golem_app_icon.obj")
            file(WRITE "${_go_icon_rc}" "101 ICON \"app_icon.ico\"\n")
            add_custom_command(
                OUTPUT "${_go_icon_obj}"
                COMMAND ${CMAKE_COMMAND} -E copy_if_different "${_go_app_icon_ico}" "${_go_icon_staged}"
                COMMAND "${_go_windres}" -O coff -i golem_app_icon.rc -o golem_app_icon.obj
                WORKING_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
                DEPENDS
                    "${_go_app_icon_ico}"
                    "${_go_icon_rc}"
                COMMENT "Compiling Golem app icon resource (${_go_app_icon_ico})"
                VERBATIM
            )
            add_custom_target(golem_overlay_icon_res DEPENDS "${_go_icon_obj}")
            add_dependencies(golem_overlay golem_overlay_icon_res)
            set_source_files_properties("${_go_icon_obj}" PROPERTIES EXTERNAL_OBJECT TRUE GENERATED TRUE)
            target_sources(golem_overlay INTERFACE "${_go_icon_obj}")
        endif()
    endif()
endif()

if(GOLEM_OVERLAY_BUILD_PREVIEW)
    add_executable(GolemOverlayPreview preview/preview_main.cpp)
    set_target_properties(GolemOverlayPreview PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}/out"
        RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_CURRENT_SOURCE_DIR}/out"
        RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_CURRENT_SOURCE_DIR}/out"
    )
    target_link_libraries(GolemOverlayPreview PRIVATE golem_overlay)
    if(WIN32)
        target_link_libraries(GolemOverlayPreview PRIVATE "${GOLEM_SDL2_ROOT}/lib/libSDL2.dll.a" m)
        target_link_options(GolemOverlayPreview PRIVATE -static-libgcc -static-libstdc++)
        add_custom_command(TARGET GolemOverlayPreview POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${GOLEM_SDL2_ROOT}/bin/SDL2.dll"
                "${CMAKE_CURRENT_SOURCE_DIR}/out/SDL2.dll"
            COMMENT "Copying SDL2.dll alongside out/GolemOverlayPreview.exe"
        )
    endif()
endif()
