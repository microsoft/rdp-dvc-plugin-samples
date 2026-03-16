// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#!/usr/bin/env node
// build-native.js - Build native addons with ClangCL -> v143 workaround for Node.js 25+ ARM64

const { execSync } = require('child_process');
const fs = require('fs');
const path = require('path');

const rootDir = path.resolve(__dirname, '..');
const buildDir = path.join(rootDir, 'build');

// Prefer MSVC v143 toolset (avoids Clang/LLVM LTCG issues on ARM64)
process.env.GYP_MSVS_ENABLE_CLANG = '0';
process.env.GYP_MSVS_TOOLSET = 'v143';
process.env.GYP_MSVS_VERSION = '2022';

function run(cmd, options = {}) {
    console.log(`> ${cmd}`);
    try {
        execSync(cmd, { 
            stdio: 'inherit', 
            cwd: rootDir,
            ...options 
        });
    } catch (error) {
        process.exit(error.status || 1);
    }
}

function patchVcxprojFiles() {
    // Workaround for Node.js 25+ on ARM64: patches ClangCL toolset to v143
    // Node.js 25 defaults to ClangCL which may not be installed in VS2022
    if (!fs.existsSync(buildDir)) {
        return;
    }
    
    console.log('Patching vcxproj files for MSVC v143 toolset...');
    
    function walkDir(dir) {
        const files = fs.readdirSync(dir);
        for (const file of files) {
            const filePath = path.join(dir, file);
            const stat = fs.statSync(filePath);
            if (stat.isDirectory()) {
                walkDir(filePath);
            } else if (file.endsWith('.vcxproj')) {
                let content = fs.readFileSync(filePath, 'utf8');
                if (content.includes('ClangCL')) {
                    content = content.replace(/ClangCL/g, 'v143');
                    fs.writeFileSync(filePath, content);
                    console.log(`  Patched: ${path.relative(buildDir, filePath)}`);
                }
            }
        }
    }
    
    walkDir(buildDir);
}

// Parse args
const isRebuild = process.argv.includes('--rebuild');

// Always clean stale obj/pdbs to avoid LNK1103 corruption across arch/toolset switches
if (fs.existsSync(buildDir)) {
    fs.rmSync(buildDir, { recursive: true, force: true });
}

// Configure
run('npx node-gyp configure --msvs_version=2022');

// Patch ClangCL -> v143
patchVcxprojFiles();

// Build
run('npx node-gyp build');

console.log('Native modules built successfully.');
