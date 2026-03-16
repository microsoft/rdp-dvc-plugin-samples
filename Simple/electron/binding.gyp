{
  "targets": [
    {
      "target_name": "rdp_dvc_server",
      "sources": [
        "native/server/server_addon.cpp",
        "native/server/simple_server.cpp",
        "native/common/ping_message_codec.cpp"
      ],
      "include_dirs": [
        "<!@(node -p \"require('node-addon-api').include\")",
        "native/common",
        "native/server"
      ],
      "dependencies": [
        "<!(node -p \"require('node-addon-api').gyp\")"
      ],
      "libraries": [
        "wtsapi32.lib"
      ],
      "defines": [
        "NODE_ADDON_API_CPP_EXCEPTIONS",
        "NAPI_VERSION=9",
        "WIN32_LEAN_AND_MEAN",
        "NOMINMAX"
      ],
      "msvs_settings": {
        "VCCLCompilerTool": {
          "ExceptionHandling": 1,
          "WholeProgramOptimization": "false",
          "AdditionalOptions": ["/std:c++20", "/GL-"]
        },
        "VCLinkerTool": {
          "LinkTimeCodeGeneration": "false"
        }
      },
      "msbuild_toolset": "v143",
      "conditions": [
        ["OS=='win'", {
          "defines": ["_WIN32_WINNT=0x0A00"]
        }]
      ]
    },
    {
      "target_name": "rdp_dvc_client",
      "sources": [
        "native/client/client_addon.cpp",
        "native/client/rdp_plugin.cpp",
        "native/common/ping_message_codec.cpp"
      ],
      "include_dirs": [
        "<!@(node -p \"require('node-addon-api').include\")",
        "native/common",
        "native/client"
      ],
      "dependencies": [
        "<!(node -p \"require('node-addon-api').gyp\")"
      ],
      "libraries": [
        "ole32.lib",
        "oleaut32.lib"
      ],
      "defines": [
        "NODE_ADDON_API_CPP_EXCEPTIONS",
        "NAPI_VERSION=9",
        "WIN32_LEAN_AND_MEAN",
        "NOMINMAX"
      ],
      "msvs_settings": {
        "VCCLCompilerTool": {
          "ExceptionHandling": 1,
          "WholeProgramOptimization": "false",
          "AdditionalOptions": ["/std:c++20", "/GL-"]
        },
        "VCLinkerTool": {
          "LinkTimeCodeGeneration": "false"
        }
      },
      "msbuild_toolset": "v143",
      "conditions": [
        ["OS=='win'", {
          "defines": ["_WIN32_WINNT=0x0A00"]
        }]
      ]
    }
  ]
}
