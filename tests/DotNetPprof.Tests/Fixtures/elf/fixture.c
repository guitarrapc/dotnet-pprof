// A tiny program with known functions, for ElfFile tests. Rebuild with build.sh.
__attribute__((noinline)) int alpha(int x) { return x * 3 + 1; }
__attribute__((noinline)) int beta(int x) { int s = 0; for (int i = 0; i < x; i++) s += alpha(i); return s; }
__attribute__((noinline, visibility("default"))) int exported_gamma(int x) { return beta(x) - x; }
static __attribute__((noinline)) int local_delta(int x) { return x ^ 0x5a; }
int main(int argc, char **argv) { (void)argv; return exported_gamma(argc) + local_delta(argc); }
