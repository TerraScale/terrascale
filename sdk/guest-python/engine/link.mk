engine.wasm: $(LINK_PYTHON_DEPS) $(SDK)/engine/shim.c $(SDK)/engine/handlers.h $(SDK)/engine/services.h $(T)/frozen.h
	$(CC) -O2 -I. -I../Include -I$(T) -D_WASI_EMULATED_SIGNAL -D_WASI_EMULATED_GETPID -D_WASI_EMULATED_PROCESS_CLOCKS -mexec-model=reactor -Wl,--stack-first,-z,stack-size=2097152,--export=bundle,--strip-all -o $@ $(SDK)/engine/shim.c $(LIBRARY) $(MODLIBS) $(LIBS)
