#!/usr/bin/env python3
"""Universal Engine & Middleware Quarantine Classifier (`engine_quarantine.py`).

Separates Studio Game Code from stock Engine (UE3/UE4), Middleware (PhysX/ICE,
Scaleform, Wwise, Bink, Havok, CRIWARE, networking/STL), and Console SDK/CRT
routines inside `config/symbol_addrs.txt`.

Rewrites `config/symbol_addrs.txt` with clean 3-tier quarantine markers
(`engine_quarantined`, `middleware_quarantined`, `sdk_quarantined`,
`crt_quarantined`), writes `config/quarantine_manifest.json`, and updates
`docs/subsystem_breakdown.md`.
"""
from __future__ import annotations

import argparse
import collections
import json
import re
from pathlib import Path
from typing import Any

SYM_RE = re.compile(r"^([A-Za-z_]\w*)\s*=\s*(0x[0-9A-Fa-f]+)\s*;(.*)$")
SIZE_RE = re.compile(r"\bsize:(0x[0-9A-Fa-f]+|\d+)", re.I)
DEM_RE = re.compile(r"\bdem:(.*)$")

DEFAULT_STUDIO_PREFIXES = ("UD3", "AD3", "FD3", "D3", "DevilsThird", "DTGame", "DTPawn", "FVGS", "TVGS", "VGS", "Valhalla")

SDK_CRT_RE = re.compile(
    r"^(?:__ghs_thunk__|__sti__|__std__|__gh_|__ghw|__T\d+|__cxa_|__vec_|_restgpr|_savegpr|_restfpr|_savefpr|__eieio|"
    r"_start$|__preinit_user$|main$|exit$|atexit$|abort$)"
)
CAFE_SDK_RE = re.compile(
    r"^(?:OS(?:AddAtomic|CompareAndSwap|LockMutex|UnlockMutex|Init|Create|Yield|Get|Set|Sleep|Fatal|Report)|"
    r"GX2|AX|FS|MEM|VPAD|KPAD|WPAD)[A-Z_]"
)
C_CRT_RE = re.compile(
    r"^(?:_|__)?(?:mem|str|wcs|print|scan|fput|fget|fopen|fclose|fread|fwrite|fseek|"
    r"malloc|free|calloc|realloc|qsort|bsearch|atoi|atof|strto|pow|sin|cos|tan|sqrt|"
    r"fabs|ceil|floor|log|exp|atan|asin|acos|ldexp|frexp|modf|fmod|rand|srand|"
    r"setjmp|longjmp|signal|raise|time|clock|locale|ctype)"
)

UE3_GLOBAL_RE = re.compile(
    r"^(?:app[A-Z]|Vector(?:Matrix|Quaternion|Transform|Normalize|Dot|Cross|Load|Store)|"
    r"Parse(?:Token|Line|Value|Object|Command|UBOOL|DWORD|INT|FLOAT)?$|"
    r"Localize(?:Error|Progress|General)?$|InsertSorted|ParticleVertexFactoryPool_|"
    r"TkDOP|kDOP|StaticConstructObject|StaticLoadObject|StaticFindObject|ConstructObject|"
    r"CastChecked|ExactCast|GetTypeHash|Exchange|Swap|Clamp|Lerp|Square|Cube|Align|"
    r"CountLeadingZeros|FloorLog2|operator\b|"
    r"RHI[A-Z]|GFX_|GInit|FlushDeferredDeletion|DumpShaderStats|DumpMaterialStats|"
    r"EmitMeshDrawEvents|ValidatePixelFormats|VerifyNoUnreachableActorsReferenced|"
    r"PreEditChange|PostEditChange|AddTrackEvent|UploadHardwareSurvey|InitSHAHashes|"
    r"InitGPUSkin|InitMorphVertex|GuardedMain|EnqueueDecalRenderDataDeletion|"
    r"Global_RefreshSecondaryViewport|ShaderPlatformFromUE3|Terrain.*IndexBuffer|"
    r"HHitProxy|HActor|HModel|HSplineProxy|IInterface_)"
)

PHYSX_TOKENS = (
    "nxphysx", "physx", "novodex", "nxfoundation", "pxscene", "pxactor", "pxphysics",
    "pxcheightfield", "pxc", "pxs", "apex", "nxmat", "nxvec", "nxquat", "nxbox", "nxplane",
    "nxray", "nxsphere", "nxcapsule", "nptask", "npscene", "npactor", "npcloth",
    "npshape", "npbody", "npjoint", "npfluid", "nppart", "npmaterial", "npphysics",
    "icemaths", "icecore", "opcode", "hulllib", "mirrormanager", "rbactor",
    "nphase", "rbelement", "fluidemitter", "shapeinstancepair", "nppoolmanager",
    "remotedebugger", "hardwareabstraction", "heightfieldshape", "trianglemeshshape",
    "wheelshape", "boxshape", "capsuleshape",
    "nvscene", "nvshape", "nvjoint", "nvfluid", "nvrawbounds", "nxbounds",
    "nxcontactpair", "nxcooking", "nxccd", "nxskeleton", "nxcontact", "nxdesc", "nxjoint",
)
PHYSX_CLASSES = {
    "Shape", "Joint", "Cloth", "Scene", "Body", "Fluid", "Box", "Capsule", "Sphere",
    "TriangleMesh", "ConvexMesh", "HeightField", "Actor", "Material", "PairManager", "SweepCache",
    "NPhaseCore", "FluidEmitter", "RbElementInteraction", "HeightFieldShape", "WheelShape",
    "ShapeInstancePair", "TriangleMeshShape", "BoxShape", "CapsuleShape", "SphereShape",
    "ConvexShape", "PlaneShape", "SceneManager", "HardwareAbstraction", "RemoteDebugger",
    "NPPoolManager", "SimplePool", "BroadPhase", "ContactStream", "ContactBuffer",
    "ContactManager", "SolverCore", "SolverBody", "IslandManager", "OverlapCheck",
    "SweepTest", "RaycastHit", "Articulation", "CompoundShape", "MeshData",
    "ConvexMeshData", "HeightFieldData", "ClothMesh", "SoftBody", "SoftBodyMesh",
    "RigidBody", "DynamicBody", "meq",
    "CCDTest", "CCDSkeleton", "SourceCCDSkeleton", "D6Joint", "PrismaticJoint",
    "CylindricalJoint", "RevoluteJoint", "FixedJoint", "PulleyJoint", "SphericalJoint",
    "DistanceJoint", "PointOnLineJoint", "PointInPlaneJoint", "AsyncScene", "MeshBuilder2",
    "TriangleMeshBuilder", "InternalTriangleMeshBuilder", "InternalTriangleMesh",
    "ConvexMeshBuilder", "ConvexMeshRuntime", "ConvexDecomposer", "UserForceFieldShapeGroup",
    "UserForceFieldLinearKernel", "ForceFieldManager", "PageBoundsInteraction",
    "RigidSceneZoner", "GaussMapBuilder", "GaussMap", "DeformableDesc", "ShapeMatcher",
    "SmoothNormals", "InteractingShapeHash", "QuadtreePruner", "OctreePruner",
    "QuadtreeCell", "OctreeCell", "FluidParticleQueue", "ReducedVertexCloud",
    "PenetrationMap", "CollisionHull", "ContactPair", "ActorPairContactReportData",
    "ActorInteraction", "PlueckerLine", "PhysicsThread", "CookingInterface",
    "AdjTriangle", "MetaZone", "SceneStats", "StreamLoad", "SpringAndDamperEffector",
    "IDPool", "SortedSet", "TaskPool", "TlsSlot", "ReadWriteMutex", "PerfMem", "PMapSample",
    "CollisionMap", "ValenciesBuilder", "SceneStats2", "InertiaTensorComputer",
    "PageBoundsElement", "DeformableMeshDesc", "AdjacenciesBuilder", "PhysicsSDK",
    "ActorPair", "LinearLooseQuadtree", "LinearLooseOctree", "CollisionHullBuilder",
    "SimplePool", "InteractingShapeHash",
}
PHYSX_PREFIXES = (
    "Nx", "Np", "Nv", "Pxc", "Pxs", "Px", "Ice", "ConvexHull", "Cloth",
    "CCD", "Convex", "TriangleMesh", "InternalTriangleMesh", "Octree", "Quadtree",
    "Fluid", "ForceField", "UserForceField", "GaussMap", "Cooking", "PenetrationMap",
    "LinearLoose", "CollisionHull", "InertiaTensor",
)
PHYSX_SUFFIXES = (
    "Joint", "Pruner", "Zoner", "Decomposer", "Effector", "Interaction",
    "MeshBuilder", "MeshBuilder2", "MeshRuntime", "MeshDesc", "HullBuilder",
)

NEX_EXACT_CLASSES = {
    "_NEX_DRV_EVENT", "DownloadIndependentServiceTokenCompleteCallback",
    "PacketBufferUnitHeap", "PacketBufferMultiUnitHeap", "sDefaultTransportCallback",
}
OTHER_MW_EXACT_CLASSES = {
    "ExtensionQuickLoad", "QuickloadUtils", "ExtensionPerformanceIdentifier",
    "PerformanceTestContent", "FileCaptureWriterFactory", "FileCaptureWriter",
}
OTHER_MW_PREFIXES = (
    "quazal_", "nj_", "tdic_", "cand_", "sent_", "conv_", "search_node", "search_word",
    "get_cand_by_", "RomanLetterGet",
)
BINK_EXACT_FUNCS = {
    "doplanes", "ExpandPlane", "decode_dcs16", "decode_dcs4", "ReadHuffTable",
    "ReadBPLossless", "cftfsub", "smallestrect",
}
SHADER_TECH_PREFIXES = (
    "GetGlare", "GetGaussian", "GetDilatativeBloom", "GetShapedBokeh",
    "GenerateBinaryShaderFiles", "GetProjPixelShaderRef", "VGSGaussianFilter",
)
WIIU_PLATFORM_UI_CLASSES = {
    "ErrorViewerWiiU", "UErrorViewerWiiU", "ProcessSwitchWiiU",
    "D3SoftKeyboardWiiU", "UD3SoftKeyboard",
}
WIIU_PLATFORM_UI_PREFIXES = (
    "ErrorViewerWiiU", "GetD3SoftKeyboardUsing", "SetD3SoftKeyboardUsing",
)
RETIRED_MP_CLASSES = {
    "DevilsThirdSocial", "UD3SocialNetwork", "FD3SocialThreadRunnable",
    "UD3MpObject", "AD3PCMultiplayBase", "UD3ChatSupport", "UD3ProfFilter",
    "UD3LeaderboardReadBase", "UD3LeaderboardWriteBase", "UD3SingleplayRankingCache",
    "UD3OnlineServiceRequest", "AD3UdpLink", "UD3JpegData", "D3ProfFilterRunnable",
}
STUDIO_EXACT_CLASSES = {"SubtitleUnitCtrl"}
STUDIO_EXACT_GLOBALS = (
    "GetCoverPushOutOffset",
    "DevilsThirdGameClearSubtitleCallback",
    "D3GameViewportClientRendTickCallback",
    "D3VerifyAnimationMatchSkeletalMesh",
)
UE3_SIG_TYPE_RE = re.compile(r"\b(?:F|U|A|T|E)[A-Z][A-Za-z0-9_]*\b|\b(?:Nx|Nv|GFx|Ak)[A-Z][A-Za-z0-9_]*\b")

SCALEFORM_TOKENS = (
    "scaleform", "gfx::", "gfxmovie", "gfxloader", "gfxfont", "gfxvalue", "gfximage",
    "gfxshape", "gfxtext", "gfxdisplay", "gfxbutton", "gfxdraw", "gfxsprite", "gfxplayer",
    "gmemory", "grenderer", "gasvalue", "garray", "gstring", "ghash", "grefcount",
    "glist", "gmutex", "gacquire", "galloc", "grc", "gas", "avm",
)

WWISE_TOKENS = (
    "ak::", "audiokinetic", "wwise", "cakbank", "cakmemory", "caksink", "caklengine",
    "cakactiveparent", "cakparameternode", "cakvpl", "cakbus", "cakpbi", "cakparentnode",
    "cakstate", "cakswitch", "cakmusic", "cakranseq", "caksound", "cakactor", "cakfx",
    "cakrtpc", "cakattenuation", "cakplayingmgr", "cakbankmgr", "cakaudio", "cakmempool",
    "akarrayallocator", "akpendingaction", "akswitchnode", "dsp::",
)

BINK_TOKENS = ("bink", "rad_", "raddbg", "radmemory")
HAVOK_TOKENS = ("havok", "hkbase", "hkmath", "hkp", "hka", "hkx")
CRIWARE_TOKENS = ("criware", "criatom", "crimanager", "crifilesystem", "adx", "sofdec")
OTHER_MW_TOKENS = (
    "websocket", "oodl", "zlib", "z_inflate", "vorbis", "ogg_", "png_", "jpeg_",
    "curl_", "openssl", "ssl_", "rsa_", "aes_", "crypto", "nws", "sqlite",
    "expat", "xml_", "freetype", "harfbuzz", "icu_", "boost::", "std::", "v3d",
    "nlib", "nn::", "tinyxml", "jsoncpp", "rapidjson", "lz4_", "zstd_",
)

UE3_TOKENS = (
    "farray", "tarray", "tmap", "tset", "tsparsearray", "tindirectarray", "tsharedptr",
    "fstring", "fname", "uobject", "uclass", "ufield", "uproperty", "ustruct", "uenum",
    "aactor", "apawn", "acontroller", "aplayercontroller", "aai", "agameinfo", "aworldinfo",
    "ucomponent", "uactorcomponent", "uprimitivecomponent", "umeshcomponent",
    "uskeletalmesh", "ustaticmesh", "utexture", "umaterial", "uworld", "ulevel",
    "upackage", "ulinker", "farchive", "fcanvas", "frender", "fd3d", "fwiiu", "fgx2",
    "fshader", "fscene", "fmatrix", "fvector", "fquat", "frotator", "fbox", "fsphere",
    "fmemory", "fmalloc", "foutputdevice", "fdefaultallocator", "fdefaultsetallocator",
    "fnodensitypolicy", "ugameengine", "uengine", "uclient", "uaudio", "usound",
    "uanim", "uparticle", "ufont", "usequence", "ukismet", "uinterp", "unavigation",
    "uphys", "ubrush", "umodel", "ulight", "ushadow", "upostprocess", "fviewport",
    "fhitresult", "ftransform", "fprimitivesceneproxy", "tuber", "tfullresrendercallback",
    "thalfresrendercallback", "fbranchingpcf", "tskeletalmeshvertexdata", "tdynamicprimitivedrawer",
    "ugfx", "unreal", "epic", "gx2", "wiiu",
)


def extract_class_name(demangled: str) -> str:
    s = demangled.strip()
    if s.startswith("(anonymous namespace)::"):
        s = s[len("(anonymous namespace)::"):]
    if "::" in s:
        cls = s.split("::", 1)[0].split()[-1].lstrip("*&")
        return re.sub(r"<.*>", "", cls)
    return s.split("(", 1)[0].split()[-1].lstrip("*&")


def classify_function(
    mangled: str,
    demangled: str,
    studio_prefixes: tuple[str, ...],
    quarantine_retired_mp: bool = False,
) -> tuple[str, str]:
    """Return (tier, sub_bucket).

    tier in: 'studio_game', 'engine_quarantined', 'middleware_quarantined',
             'sdk_quarantined', 'crt_quarantined'.
    """
    s = demangled or mangled
    # Strip Green Hills `[static in <build_path>]` / `_static_in_<build_path>` suffixes before
    # matching studio tokens so middleware compiled inside `G:\projects\DevilsThird\External\...`
    # is never misclassified as studio gameplay.
    s_sig = re.split(r"\s*\[static in\b|_static_in_", s, maxsplit=1)[0].strip()
    low = s_sig.lower()
    full_low = s.lower()
    cls = extract_class_name(s_sig)

    if SDK_CRT_RE.match(mangled):
        return "crt_quarantined", "compiler_thunk"
    if (
        C_CRT_RE.match(mangled)
        or CAFE_SDK_RE.match(cls)
        or CAFE_SDK_RE.match(mangled)
        or cls == "OnKeyboardDetached"
        or "_KBDDevEvent" in s_sig
    ):
        return "sdk_quarantined", "cafe_sdk_crt"
    if (
        cls.startswith("Nex")
        or s_sig.startswith("NexDrv")
        or cls in NEX_EXACT_CLASSES
        or s_sig.startswith(("quazal_", "PacketBuffer"))
        or any(tok in s_sig for tok in ("PacketBufferUnitHeap", "PacketBufferMultiUnitHeap", "sDefaultTransportCallback"))
    ):
        return "sdk_quarantined", "nintendo_nex"

    if quarantine_retired_mp:
        if cls in WIIU_PLATFORM_UI_CLASSES or cls.startswith(WIIU_PLATFORM_UI_PREFIXES) or s_sig.startswith(WIIU_PLATFORM_UI_PREFIXES):
            return "sdk_quarantined", "wiiu_platform_ui"
        if (
            cls in RETIRED_MP_CLASSES
            or cls.startswith(("ADevilsThirdFlagStand", "D3JpegEnc"))
            or "MLRS" in cls
            or s_sig.startswith("GetD3GameServerDirectory")
        ):
            return "middleware_quarantined", "studio_online_mp_retired"
        if s_sig.startswith(("AutoInitializeRegistrants", "AutoGenerateNames")):
            return "engine_quarantined", "ue3_static_init"

    # Explicit studio shader templates like TVGS*/FVGS* are engine shaders written by studio;
    # keep them in engine_quarantined unless user puts VGS explicitly for gameplay.
    if (
        (cls.startswith(("TVGS", "FVGS")) and ("PS" in cls or "VS" in cls or "Shader" in cls or "Proxy" in cls))
        or s_sig.startswith(SHADER_TECH_PREFIXES)
    ):
        return "engine_quarantined", "ue3_studio_shaders"

    # Check Green Hills static initializers early so Unity_* UE3/middleware initializers
    # are quarantined unless explicitly belonging to studio game files.
    if s_sig.startswith("[static initializer for ") or "static_initializer" in s_sig:
        init_low = s_sig.lower()
        if any(k in init_low for k in ("wwise", "physx", "scaleform", "bink", "havok")):
            return "middleware_quarantined", "middleware_static_init"
        if not quarantine_retired_mp and any(k in init_low for k in ("devilsthird", "d3game", "d3ui", "d3player", "d3ai")):
            return "studio_game", "studio_static_init"
        return "engine_quarantined", "ue3_static_init"

    # Nintendo iWnn Japanese IME & Bink/codec helpers
    if cls in BINK_EXACT_FUNCS or s_sig.split("(", 1)[0].strip() in BINK_EXACT_FUNCS:
        return "middleware_quarantined", "middleware_bink"
    if (
        "NJ_CLASS" in s_sig
        or "NJC_" in s_sig
        or s_sig.startswith(OTHER_MW_PREFIXES)
        or cls in OTHER_MW_EXACT_CLASSES
        or cls.startswith(("ExtensionQuickLoad", "QuickloadUtils", "FileCaptureWriter"))
    ):
        return "middleware_quarantined", "middleware_other"

    # Check studio gameplay classes FIRST so D3*/UD3*/AD3* are never swallowed by UE3 rules
    # (exclude Direct3D 'D3D' false positives).
    if cls in STUDIO_EXACT_CLASSES or s_sig.startswith(STUDIO_EXACT_GLOBALS):
        return "studio_game", "studio_gameplay"
    if "d3d" not in low and any(cls.startswith(pfx) for pfx in studio_prefixes):
        if cls not in ("D3D", "D3DX") and not cls.startswith("D3D"):
            return "studio_game", "studio_gameplay"
    if any(k in s_sig for k in ("ErrorViewerWiiU", "ProcessSwitchWiiU", "DevilsThird", "Valhalla")):
        if not cls.startswith(("TVGS", "FVGS")):
            return "studio_game", "studio_gameplay"

    # Middleware checks
    if any(tok in full_low for tok in WWISE_TOKENS) or cls in ("AK", "DSP") or cls.startswith(("CAk", "Ak")):
        return "middleware_quarantined", "middleware_wwise"
    if any(tok in full_low for tok in SCALEFORM_TOKENS) or cls.startswith(("GFx", "GAS")):
        return "middleware_quarantined", "middleware_scaleform"
    if (
        any(tok in full_low for tok in PHYSX_TOKENS)
        or cls in PHYSX_CLASSES
        or cls.startswith(PHYSX_PREFIXES)
        or cls.endswith(PHYSX_SUFFIXES)
        or "PxInteraction" in s_sig
        or "CONVEXHULLCREATE" in s_sig
        or "SceneStatisticEnum" in s_sig
    ):
        return "middleware_quarantined", "middleware_physx"
    if any(tok in full_low for tok in BINK_TOKENS):
        return "middleware_quarantined", "middleware_bink"
    if any(tok in full_low for tok in HAVOK_TOKENS):
        return "middleware_quarantined", "middleware_havok"
    if any(tok in full_low for tok in CRIWARE_TOKENS):
        return "middleware_quarantined", "middleware_criware"
    if any(tok in full_low for tok in OTHER_MW_TOKENS):
        return "middleware_quarantined", "middleware_other"

    # Stock UE3 / UE4 engine checks
    if (
        s_sig.startswith(("AutoInitializeRegistrants", "AutoGenerateNames", "Move<", "Sort<", "void Sort<", "void TickDeferredComponents<", "void InitLocalVertexFactoryComponents<", "void InitMorphVertexFactoryComponents<", "void InitGPUSkinVertexFactoryComponents<"))
        or cls in ("MatineeKeyReduction", "Move", "Sort")
    ):
        return "engine_quarantined", "ue3_engine"
    if any(tok in low for tok in UE3_TOKENS):
        return "engine_quarantined", "ue3_engine"
    if UE3_GLOBAL_RE.match(cls) or UE3_GLOBAL_RE.match(s_sig):
        return "engine_quarantined", "ue3_globals"
    if "(anonymous namespace)::" in low and any(k in low for k in ("physx", "wwise", "scaleform", "unreal", "shader", "render", "particle", "sound", "audio", "mesh", "texture", "material", "slate", "canvas", "font", "actor", "component")):
        return "engine_quarantined", "ue3_anon_helpers"
    if re.match(r"^(?:F[A-Z]|T[A-Z]|U[A-Z]|A[A-Z]|S[A-Z])", cls):
        return "engine_quarantined", "ue3_engine"
    if cls.endswith(">") or cls[:1].isdigit():
        return "engine_quarantined", "ue3_templates"

    # Remaining unclassed global functions whose signatures reference UE3/middleware types
    if "::" not in s_sig and UE3_SIG_TYPE_RE.search(s_sig):
        return "engine_quarantined", "ue3_globals"

    # Remaining unclassified functions stay in studio_game so nothing real is silently hidden
    return "studio_game", "studio_unclassified"


def run_quarantine(
    repo: Path,
    studio_prefixes: tuple[str, ...],
    dry_run: bool = False,
    quarantine_retired_mp: bool = False,
) -> dict[str, Any]:
    sym_path = repo / "config" / "symbol_addrs.txt"
    if not sym_path.is_file():
        raise FileNotFoundError(f"symbol_addrs.txt not found: {sym_path}")

    raw_lines = sym_path.read_text(encoding="utf-8", errors="replace").splitlines()
    out_lines: list[str] = []

    tier_counts: collections.Counter[str] = collections.Counter()
    tier_bytes: collections.Counter[str] = collections.Counter()
    sub_counts: collections.Counter[str] = collections.Counter()
    sub_bytes: collections.Counter[str] = collections.Counter()
    studio_classes: collections.Counter[str] = collections.Counter()

    for line in raw_lines:
        m = SYM_RE.match(line)
        if not m:
            out_lines.append(line)
            continue
        name, addr_str, rest = m.group(1), m.group(2), m.group(3)
        if "type:func" not in rest.lower():
            out_lines.append(line)
            continue

        sm = SIZE_RE.search(rest)
        sz = int(sm.group(1), 0) if sm else 0
        dm = DEM_RE.search(rest)
        dem = dm.group(1).strip() if dm else name

        tier, sub = classify_function(name, dem, studio_prefixes, quarantine_retired_mp=quarantine_retired_mp)
        tier_counts[tier] += 1
        tier_bytes[tier] += sz
        sub_counts[sub] += 1
        sub_bytes[sub] += sz
        if tier == "studio_game":
            studio_classes[extract_class_name(dem)] += 1

        marker = "" if tier == "studio_game" else f" {tier}"
        clean_dem = dem.replace("\n", " ").replace("*/", "* /")[:140]
        sz_tok = f"size:0x{sz:X}" if sm else "size:0x0"
        out_lines.append(f"{name} = {addr_str}; // type:func {sz_tok} bucket:{sub}{marker} dem:{clean_dem}")

    total_funcs = sum(tier_counts.values())
    total_bytes = sum(tier_bytes.values())
    manifest = {
        "repo": str(repo),
        "studio_prefixes": list(studio_prefixes),
        "total_functions": total_funcs,
        "total_code_bytes": total_bytes,
        "tiers": {
            t: {
                "functions": tier_counts[t],
                "code_bytes": tier_bytes[t],
                "pct_functions": round(tier_counts[t] * 100.0 / max(1, total_funcs), 2),
                "pct_bytes": round(tier_bytes[t] * 100.0 / max(1, total_bytes), 2),
            }
            for t in ("studio_game", "engine_quarantined", "middleware_quarantined", "sdk_quarantined", "crt_quarantined")
        },
        "sub_buckets": {
            b: {"functions": sub_counts[b], "code_bytes": sub_bytes[b]}
            for b, _ in sub_counts.most_common()
        },
        "top_studio_classes": [
            {"class": c, "functions": n} for c, n in studio_classes.most_common(30)
        ],
    }

    if not dry_run:
        sym_path.write_text("\n".join(out_lines) + "\n", encoding="utf-8")
        (repo / "config" / "quarantine_manifest.json").write_text(
            json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
        )
        docs_dir = repo / "docs"
        docs_dir.mkdir(parents=True, exist_ok=True)
        md = [
            f"# Quarantine & Subsystem Breakdown — {repo.parent.name}",
            "",
            f"- **Total functions:** `{total_funcs:,}` (`{total_bytes:,}` bytes / `{total_bytes / (1024*1024):.2f}` MiB)",
            f"- **Studio game target:** `{tier_counts['studio_game']:,}` functions (`{tier_bytes['studio_game']:,}` bytes / `{tier_bytes['studio_game'] / (1024*1024):.2f}` MiB)",
            f"- **Quarantined (Engine + Middleware + SDK + CRT):** `{total_funcs - tier_counts['studio_game']:,}` functions (`{(total_bytes - tier_bytes['studio_game']) / (1024*1024):.2f}` MiB)",
            "",
            "## 3-Tier Quarantine Summary",
            "",
            "| Tier | Functions | Code Bytes | % Funcs | % Bytes |",
            "| :--- | ---: | ---: | ---: | ---: |",
        ]
        for t, row in manifest["tiers"].items():
            md.append(f"| `{t}` | {row['functions']:,} | {row['code_bytes']:,} | {row['pct_functions']:.1f}% | {row['pct_bytes']:.1f}% |")
        md += ["", "## Detailed Sub-Buckets", "", "| Sub-Bucket | Functions | Code Bytes |", "| :--- | ---: | ---: |"]
        for b, row in manifest["sub_buckets"].items():
            md.append(f"| `{b}` | {row['functions']:,} | {row['code_bytes']:,} |")
        md += ["", "## Top Studio Classes", "", "| Class | Functions |", "| :--- | ---: |"]
        for row in manifest["top_studio_classes"]:
            md.append(f"| `{row['class']}` | {row['functions']:,} |")
        (docs_dir / "subsystem_breakdown.md").write_text("\n".join(md) + "\n", encoding="utf-8")

    return manifest


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--repo", type=Path, required=True, help="Target semantic/<Game>/decomp directory")
    ap.add_argument(
        "--studio-prefixes",
        default=",".join(DEFAULT_STUDIO_PREFIXES),
        help="Comma-separated studio class prefixes to keep in studio_game",
    )
    ap.add_argument("--dry-run", action="store_true", help="Classify and print summary without writing files")
    ap.add_argument(
        "--quarantine-retired-mp",
        action="store_true",
        help="Also quarantine dead/retired online multiplayer, social, leaderboard, MLRS, and console OS-UI glue",
    )
    args = ap.parse_args()

    prefixes = tuple(p.strip() for p in args.studio_prefixes.split(",") if p.strip())
    manifest = run_quarantine(
        args.repo.resolve(),
        prefixes,
        dry_run=args.dry_run,
        quarantine_retired_mp=args.quarantine_retired_mp,
    )
    tiers = manifest["tiers"]
    print(
        f"[engine_quarantine] total={manifest['total_functions']:,} ({manifest['total_code_bytes'] / (1024*1024):.2f} MiB) | "
        f"studio={tiers['studio_game']['functions']:,} ({tiers['studio_game']['code_bytes'] / (1024*1024):.2f} MiB) | "
        f"engine={tiers['engine_quarantined']['functions']:,} | "
        f"middleware={tiers['middleware_quarantined']['functions']:,} | "
        f"sdk+crt={tiers['sdk_quarantined']['functions'] + tiers['crt_quarantined']['functions']:,}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
