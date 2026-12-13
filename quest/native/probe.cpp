// HaymakerMP Quest probe. Built as libsteam_api.so: the game's libUE4.so already loads a library by that name
// (a Steam stub that does nothing on Quest). We depend on the original, renamed to libsteam_org.so, so every
// SteamAPI_* symbol the engine imports still resolves to it. This file only proves we can run inside the game:
// it hooks the engine's per-frame Tick on the game thread (by giving GEngine a copy of its vtable, no code patching)
// and writes what it finds to /sdcard/Android/data/com.BruteForceSoftware.haymaker/files/hmp_probe.txt.
#include <android/log.h>
#include <dlfcn.h>
#include <link.h>
#include <pthread.h>
#include <unistd.h>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>

#define LOG(...) __android_log_print(ANDROID_LOG_INFO, "HaymakerMP", __VA_ARGS__)
static const char* OUT_DIR = "/sdcard/Android/data/com.BruteForceSoftware.haymaker/files/";

struct FString { char16_t* Data; int32_t Num; int32_t Max; };
struct FUObjectItem { void* Object; int32_t Flags; int32_t ClusterRootIndex; int32_t SerialNumber; };
struct FChunkedFixedUObjectArray { FUObjectItem** Objects; FUObjectItem* PreAllocated; int32_t MaxElements; int32_t NumElements; int32_t MaxChunks; int32_t NumChunks; };
struct FUObjectArray { int32_t ObjFirstGCIndex; int32_t ObjLastNonGCIndex; int32_t MaxObjectsNotConsideredByGC; bool OpenForDisregardForGC; FChunkedFixedUObjectArray ObjObjects; };

using GetFullNameFn = void (*)(const void* self, const void* stopOuter, FString& out, int flags);
using FreeFn = void (*)(void*);
using TickFn = void (*)(void* self, float dt, bool idle);

static void** GEnginePtr;
static FUObjectArray* GObjects;
static GetFullNameFn GetFullName;
static FreeFn MemFree;
static TickFn OrigTick;
static long Frames;

static std::string Utf8(const FString& s) {
    std::string out;
    for (int i = 0; s.Data && i < s.Num && s.Data[i]; i++) {
        char16_t c = s.Data[i];
        if (c < 0x80) out += (char)c;
        else if (c < 0x800) { out += (char)(0xC0 | (c >> 6)); out += (char)(0x80 | (c & 0x3F)); }
        else { out += (char)(0xE0 | (c >> 12)); out += (char)(0x80 | ((c >> 6) & 0x3F)); out += (char)(0x80 | (c & 0x3F)); }
    }
    return out;
}

static std::string NameOf(void* obj) {
    FString s{};
    GetFullName(obj, nullptr, s, 0);
    std::string r = Utf8(s);
    if (s.Data) MemFree(s.Data);
    return r;
}

// Write every class (native and Blueprint) plus a few objects we rely on, so we can compare with the PC dumps.
static void Dump(const char* tag) {
    std::string path = std::string(OUT_DIR) + "hmp_probe_" + tag + ".txt";
    FILE* f = fopen(path.c_str(), "w");
    if (!f) { LOG("can't write %s", path.c_str()); return; }
    auto& a = GObjects->ObjObjects;
    fprintf(f, "frames %ld objects %d chunks %d\n", Frames, a.NumElements, a.NumChunks);
    int classes = 0, all = 0;
    const char* interesting[] = { "BP_VRPhysicsPawn_V2C", "BPO_Settings_C", "BP_WidgetHolder_C", "BP_SteelPipee_C",
                                  "BPW_HomeMenu_Octagon", "BP_PersistentSaveGame", "TextRenderActor", "GameInstance" };
    for (int i = 0; i < a.NumElements; i++) {
        FUObjectItem* item = &a.Objects[i / 65536][i % 65536];
        if (!item->Object) continue;
        all++;
        std::string n = NameOf(item->Object);
        bool isClass = n.rfind("Class ", 0) == 0 || n.rfind("BlueprintGeneratedClass ", 0) == 0 || n.rfind("WidgetBlueprintGeneratedClass ", 0) == 0;
        bool hit = false;
        for (auto* k : interesting) if (n.find(k) != std::string::npos) { hit = true; break; }
        if (isClass) classes++;
        if (isClass || hit || n.rfind("World ", 0) == 0) fprintf(f, "%s\n", n.c_str());
    }
    fprintf(f, "total live objects %d, classes %d\n", all, classes);
    fclose(f);
    LOG("dump %s: %d objects, %d classes", tag, all, classes);
}

static void HookedTick(void* self, float dt, bool idle) {
    OrigTick(self, dt, idle);
    Frames++;
    if (Frames == 1) LOG("game-thread tick hook running");
    if (Frames == 900) Dump("boot");      // ~10 s after the engine starts ticking
    if (Frames == 5400) Dump("later");    // ~1 min: menu/map loaded
}

// st_size of the libUE4.so dynamic symbol at this address, read from the loaded image's .dynsym.
// Symbol count = (DT_VERSYM - DT_SYMTAB) / sizeof(Sym): .gnu.version directly follows .dynsym in this build.
static size_t SymbolSize(void* addr) {
    struct Ctx { void* addr; size_t size; } ctx{addr, 0};
    dl_iterate_phdr([](dl_phdr_info* in, size_t, void* p) -> int {
        auto* c = (Ctx*)p;
        if (!in->dlpi_name || !strstr(in->dlpi_name, "libUE4.so")) return 0;
        const ElfW(Dyn)* dyn = nullptr;
        for (int i = 0; i < in->dlpi_phnum; i++)
            if (in->dlpi_phdr[i].p_type == PT_DYNAMIC) dyn = (const ElfW(Dyn)*)(in->dlpi_addr + in->dlpi_phdr[i].p_vaddr);
        if (!dyn) return 1;
        ElfW(Addr) symtab = 0, versym = 0;
        for (; dyn->d_tag != DT_NULL; dyn++) {
            if (dyn->d_tag == DT_SYMTAB) symtab = dyn->d_un.d_ptr;
            if (dyn->d_tag == DT_VERSYM) versym = dyn->d_un.d_ptr;
        }
        if (!symtab || versym <= symtab) return 1;
        if (symtab < in->dlpi_addr) { symtab += in->dlpi_addr; versym += in->dlpi_addr; }
        auto* syms = (const ElfW(Sym)*)symtab;
        size_t n = (versym - symtab) / sizeof(ElfW(Sym));
        for (size_t i = 0; i < n; i++)
            if (syms[i].st_value && (void*)(in->dlpi_addr + syms[i].st_value) == c->addr) { c->size = syms[i].st_size; break; }
        return 1;
    }, &ctx);
    return ctx.size;
}

static void* Setup(void*) {
    LOG("probe loaded into %d, waiting for the engine", getpid());
    void* ue = nullptr;
    for (int i = 0; i < 1200 && !ue; i++) { ue = dlopen("libUE4.so", RTLD_NOW | RTLD_NOLOAD); if (!ue) usleep(100000); }
    if (!ue) { LOG("libUE4.so never loaded"); return nullptr; }
    GEnginePtr = (void**)dlsym(ue, "GEngine");
    GObjects = (FUObjectArray*)dlsym(ue, "GUObjectArray");
    GetFullName = (GetFullNameFn)dlsym(ue, "_ZNK18UObjectBaseUtility11GetFullNameEPK7UObjectR7FString20EObjectFullNameFlags");
    MemFree = (FreeFn)dlsym(ue, "_ZN7FMemory4FreeEPv");
    void* gameTick = dlsym(ue, "_ZN11UGameEngine4TickEfb");
    LOG("symbols: GEngine %p GUObjectArray %p GetFullName %p Free %p UGameEngine::Tick %p", GEnginePtr, GObjects, GetFullName, MemFree, gameTick);
    if (!GEnginePtr || !GObjects || !GetFullName || !MemFree || !gameTick) return nullptr;
    for (int i = 0; i < 1800 && !*GEnginePtr; i++) usleep(100000);
    void* engine = *GEnginePtr;
    if (!engine) { LOG("GEngine never set"); return nullptr; }
    usleep(2000000);   // let engine init settle before touching its vtable
    void** vtbl = *(void***)engine;
    int slot = -1;
    for (int i = 0; i < 1024; i++) if (vtbl[i] == gameTick) { slot = i; break; }
    if (slot < 0) { LOG("UGameEngine::Tick not found in GEngine's vtable (engine class differs?)"); return nullptr; }
    // Copy the whole vtable symbol (its exact size comes from the engine's symbol table; it starts with
    // offset-to-top and RTTI before the address objects point at) and point GEngine at the copy.
    Dl_info info{};
    if (!dladdr(vtbl, &info) || !info.dli_saddr) { LOG("can't find GEngine's vtable symbol"); return nullptr; }
    size_t bytes = SymbolSize(info.dli_saddr), head = (char*)vtbl - (char*)info.dli_saddr;
    if (!bytes) { LOG("vtable symbol size unknown"); return nullptr; }
    LOG("GEngine vtable %s: %zu entries, object points %zu bytes in", info.dli_sname ? info.dli_sname : "?", bytes / 8, head);
    if (head + (slot + 1) * sizeof(void*) > bytes) { LOG("Tick slot outside the vtable symbol"); return nullptr; }
    char* copy = (char*)malloc(bytes);
    memcpy(copy, info.dli_saddr, bytes);
    void** newVtbl = (void**)(copy + head);
    OrigTick = (TickFn)vtbl[slot];
    newVtbl[slot] = (void*)&HookedTick;
    __atomic_store_n((void***)engine, newVtbl, __ATOMIC_RELEASE);
    LOG("hooked UGameEngine::Tick at vtable slot %d", slot);
    FILE* f = fopen((std::string(OUT_DIR) + "hmp_probe_loaded.txt").c_str(), "w");
    if (f) { fprintf(f, "probe loaded, tick hooked at slot %d\n", slot); fclose(f); }
    return nullptr;
}

__attribute__((constructor)) static void OnLoad() {
    pthread_t t;
    pthread_create(&t, nullptr, Setup, nullptr);
    pthread_detach(t);
}
