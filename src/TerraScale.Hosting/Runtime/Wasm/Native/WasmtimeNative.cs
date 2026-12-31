using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TerraScale.Hosting.Runtime.Wasm.Native;

internal static unsafe partial class WasmtimeNative
{
    private const string LibraryName = "wasmtime";

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_context_has_exception")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool ContextHasException(nint context);

    [LibraryImport(LibraryName, EntryPoint = "wasm_config_new")]
    internal static partial nint ConfigNew();

    [LibraryImport(LibraryName, EntryPoint = "wasm_config_delete")]
    internal static partial void ConfigDelete(nint config);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_strategy_set")]
    internal static partial void ConfigStrategySet(nint config, byte strategy);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_cranelift_opt_level_set")]
    internal static partial void ConfigCraneliftOptLevelSet(nint config, byte optLevel);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_profiler_set")]
    internal static partial void ConfigProfilerSet(nint config, byte profiler);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_debug_info_set")]
    internal static partial void ConfigDebugInfoSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_consume_fuel_set")]
    internal static partial void ConfigConsumeFuelSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_epoch_interruption_set")]
    internal static partial void ConfigEpochInterruptionSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_max_wasm_stack_set")]
    internal static partial void ConfigMaxWasmStackSet(nint config, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_parallel_compilation_set")]
    internal static partial void ConfigParallelCompilationSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_memory_init_cow_set")]
    internal static partial void ConfigMemoryInitCowSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_signals_based_traps_set")]
    internal static partial void ConfigSignalsBasedTrapsSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_native_unwind_info_set")]
    internal static partial void ConfigNativeUnwindInfoSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_threads_set")]
    internal static partial void ConfigWasmThreadsSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_shared_memory_set")]
    internal static partial void ConfigSharedMemorySet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_tail_call_set")]
    internal static partial void ConfigWasmTailCallSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_reference_types_set")]
    internal static partial void ConfigWasmReferenceTypesSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_function_references_set")]
    internal static partial void ConfigWasmFunctionReferencesSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_gc_set")]
    internal static partial void ConfigWasmGcSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_gc_support_set")]
    internal static partial void ConfigGcSupportSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_simd_set")]
    internal static partial void ConfigWasmSimdSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_relaxed_simd_set")]
    internal static partial void ConfigWasmRelaxedSimdSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_bulk_memory_set")]
    internal static partial void ConfigWasmBulkMemorySet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_multi_value_set")]
    internal static partial void ConfigWasmMultiValueSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_multi_memory_set")]
    internal static partial void ConfigWasmMultiMemorySet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_memory64_set")]
    internal static partial void ConfigWasmMemory64Set(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_wide_arithmetic_set")]
    internal static partial void ConfigWasmWideArithmeticSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_exceptions_set")]
    internal static partial void ConfigWasmExceptionsSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_custom_page_sizes_set")]
    internal static partial void ConfigWasmCustomPageSizesSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_compact_imports_set")]
    internal static partial void ConfigWasmCompactImportsSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_stack_switching_set")]
    internal static partial void ConfigWasmStackSwitchingSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_config_wasm_component_model_set")]
    internal static partial void ConfigWasmComponentModelSet(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_new")]
    internal static partial nint PoolingConfigNew();

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_delete")]
    internal static partial void PoolingConfigDelete(nint poolingConfig);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_total_core_instances_set")]
    internal static partial void PoolingConfigTotalCoreInstancesSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_total_memories_set")]
    internal static partial void PoolingConfigTotalMemoriesSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_total_tables_set")]
    internal static partial void PoolingConfigTotalTablesSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_max_memories_per_module_set")]
    internal static partial void PoolingConfigMaxMemoriesPerModuleSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_max_tables_per_module_set")]
    internal static partial void PoolingConfigMaxTablesPerModuleSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_max_memory_size_set")]
    internal static partial void PoolingConfigMaxMemorySizeSet(nint poolingConfig, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_table_elements_set")]
    internal static partial void PoolingConfigTableElementsSet(nint poolingConfig, nuint elements);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_max_unused_warm_slots_set")]
    internal static partial void PoolingConfigMaxUnusedWarmSlotsSet(nint poolingConfig, uint slots);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_linear_memory_keep_resident_set")]
    internal static partial void PoolingConfigLinearMemoryKeepResidentSet(nint poolingConfig, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_table_keep_resident_set")]
    internal static partial void PoolingConfigTableKeepResidentSet(nint poolingConfig, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_total_component_instances_set")]
    internal static partial void PoolingConfigTotalComponentInstancesSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_config_total_gc_heaps_set")]
    internal static partial void PoolingConfigTotalGcHeapsSet(nint poolingConfig, uint count);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_pooling_allocation_strategy_set")]
    internal static partial void PoolingAllocationStrategySet(nint config, nint poolingConfig);

    [LibraryImport(LibraryName, EntryPoint = "wasm_engine_new_with_config")]
    internal static partial nint EngineNewWithConfig(nint config);

    [LibraryImport(LibraryName, EntryPoint = "wasm_engine_delete")]
    internal static partial void EngineDelete(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_engine_increment_epoch")]
    [SuppressGCTransition]
    internal static partial void EngineIncrementEpoch(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_error_new", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ErrorNew(string message);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_error_delete")]
    internal static partial void ErrorDelete(nint error);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_error_message")]
    internal static partial void ErrorMessage(nint error, out WasmByteVec message);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_error_wasm_trace")]
    internal static partial void ErrorWasmTrace(nint error, out WasmPtrVec frames);

    [LibraryImport(LibraryName, EntryPoint = "wasm_byte_vec_delete")]
    internal static partial void ByteVecDelete(ref WasmByteVec vec);

    [LibraryImport(LibraryName, EntryPoint = "wasm_valtype_new")]
    internal static partial nint ValtypeNew(byte kind);

    [LibraryImport(LibraryName, EntryPoint = "wasm_valtype_kind")]
    [SuppressGCTransition]
    internal static partial byte ValtypeKind(nint valtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_valtype_vec_new_empty")]
    internal static partial void ValtypeVecNewEmpty(out WasmPtrVec vec);

    [LibraryImport(LibraryName, EntryPoint = "wasm_valtype_vec_new")]
    internal static partial void ValtypeVecNew(out WasmPtrVec vec, nuint size, nint* data);

    [LibraryImport(LibraryName, EntryPoint = "wasm_functype_new")]
    internal static partial nint FunctypeNew(ref WasmPtrVec parameters, ref WasmPtrVec results);

    [LibraryImport(LibraryName, EntryPoint = "wasm_functype_delete")]
    internal static partial void FunctypeDelete(nint functype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_functype_params")]
    [SuppressGCTransition]
    internal static partial WasmPtrVec* FunctypeParams(nint functype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_functype_results")]
    [SuppressGCTransition]
    internal static partial WasmPtrVec* FunctypeResults(nint functype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_externtype_kind")]
    [SuppressGCTransition]
    internal static partial byte ExterntypeKind(nint externtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_externtype_as_functype_const")]
    [SuppressGCTransition]
    internal static partial nint ExterntypeAsFunctypeConst(nint externtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_externtype_as_memorytype_const")]
    [SuppressGCTransition]
    internal static partial nint ExterntypeAsMemorytypeConst(nint externtype);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_memorytype_is64")]
    [SuppressGCTransition]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool MemorytypeIs64(nint memorytype);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_memorytype_isshared")]
    [SuppressGCTransition]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool MemorytypeIsShared(nint memorytype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_importtype_module")]
    [SuppressGCTransition]
    internal static partial WasmByteVec* ImporttypeModule(nint importtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_importtype_name")]
    [SuppressGCTransition]
    internal static partial WasmByteVec* ImporttypeName(nint importtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_importtype_type")]
    [SuppressGCTransition]
    internal static partial nint ImporttypeType(nint importtype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_importtype_vec_delete")]
    internal static partial void ImporttypeVecDelete(ref WasmPtrVec vec);

    [LibraryImport(LibraryName, EntryPoint = "wasm_exporttype_name")]
    [SuppressGCTransition]
    internal static partial WasmByteVec* ExporttypeName(nint exporttype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_exporttype_type")]
    [SuppressGCTransition]
    internal static partial nint ExporttypeType(nint exporttype);

    [LibraryImport(LibraryName, EntryPoint = "wasm_exporttype_vec_delete")]
    internal static partial void ExporttypeVecDelete(ref WasmPtrVec vec);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_new")]
    internal static partial nint ModuleNew(nint engine, byte* wasm, nuint wasmLen, out nint module);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_delete")]
    internal static partial void ModuleDelete(nint module);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_imports")]
    internal static partial void ModuleImports(nint module, out WasmPtrVec imports);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_exports")]
    internal static partial void ModuleExports(nint module, out WasmPtrVec exports);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_serialize")]
    internal static partial nint ModuleSerialize(nint module, out WasmByteVec bytes);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_deserialize")]
    internal static partial nint ModuleDeserialize(nint engine, byte* bytes, nuint bytesLen, out nint module);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_module_deserialize_file", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ModuleDeserializeFile(nint engine, string path, out nint module);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_linker_new")]
    internal static partial nint LinkerNew(nint engine);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_linker_delete")]
    internal static partial void LinkerDelete(nint linker);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_linker_define_func_unchecked")]
    internal static partial nint LinkerDefineFuncUnchecked(
        nint linker,
        byte* module,
        nuint moduleLen,
        byte* name,
        nuint nameLen,
        nint functype,
        delegate* unmanaged[Cdecl]<nint, nint, WasmtimeValRaw*, nuint, nint> callback,
        nint data,
        delegate* unmanaged[Cdecl]<nint, void> finalizer);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_linker_instantiate_pre")]
    internal static partial nint LinkerInstantiatePre(nint linker, nint module, out nint instancePre);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_instance_pre_delete")]
    internal static partial void InstancePreDelete(nint instancePre);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_instance_pre_instantiate")]
    internal static partial nint InstancePreInstantiate(
        nint instancePre,
        nint context,
        out WasmtimeNativeInstance instance,
        out nint trap);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_instance_export_get")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool InstanceExportGet(
        nint context,
        in WasmtimeNativeInstance instance,
        byte* name,
        nuint nameLen,
        out WasmtimeExtern item);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_extern_delete")]
    internal static partial void ExternDelete(ref WasmtimeExtern item);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_store_new")]
    internal static partial nint StoreNew(
        nint engine,
        nint data,
        delegate* unmanaged[Cdecl]<nint, void> finalizer);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_store_delete")]
    internal static partial void StoreDelete(nint store);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_store_context")]
    [SuppressGCTransition]
    internal static partial nint StoreContext(nint store);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_store_limiter")]
    internal static partial void StoreLimiter(
        nint store,
        long memorySize,
        long tableElements,
        long instances,
        long tables,
        long memories);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_context_get_data")]
    [SuppressGCTransition]
    internal static partial nint ContextGetData(nint context);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_context_set_epoch_deadline")]
    [SuppressGCTransition]
    internal static partial void ContextSetEpochDeadline(nint context, ulong ticksBeyondCurrent);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_store_epoch_deadline_callback")]
    internal static partial void StoreEpochDeadlineCallback(
        nint store,
        delegate* unmanaged[Cdecl]<nint, nint, ulong*, byte*, nint> callback,
        nint data,
        delegate* unmanaged[Cdecl]<nint, void> finalizer);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_caller_context")]
    [SuppressGCTransition]
    internal static partial nint CallerContext(nint caller);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_func_call_unchecked")]
    internal static partial nint FuncCallUnchecked(
        nint context,
        in WasmtimeFunc func,
        WasmtimeValRaw* argsAndResults,
        nuint argsAndResultsLen,
        out nint trap);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_memory_data")]
    [SuppressGCTransition]
    internal static partial byte* MemoryData(nint context, in WasmtimeMemory memory);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_memory_data_size")]
    [SuppressGCTransition]
    internal static partial nuint MemoryDataSize(nint context, in WasmtimeMemory memory);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_trap_new")]
    internal static partial nint TrapNew(byte* message, nuint messageLen);

    [LibraryImport(LibraryName, EntryPoint = "wasm_trap_delete")]
    internal static partial void TrapDelete(nint trap);

    [LibraryImport(LibraryName, EntryPoint = "wasm_trap_message")]
    internal static partial void TrapMessage(nint trap, out WasmByteVec message);

    [LibraryImport(LibraryName, EntryPoint = "wasm_trap_trace")]
    internal static partial void TrapTrace(nint trap, out WasmPtrVec frames);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_trap_code")]
    [SuppressGCTransition]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool TrapCode(nint trap, out byte code);

    [LibraryImport(LibraryName, EntryPoint = "wasm_frame_func_index")]
    [SuppressGCTransition]
    internal static partial uint FrameFuncIndex(nint frame);

    [LibraryImport(LibraryName, EntryPoint = "wasm_frame_func_offset")]
    [SuppressGCTransition]
    internal static partial nuint FrameFuncOffset(nint frame);

    [LibraryImport(LibraryName, EntryPoint = "wasm_frame_module_offset")]
    [SuppressGCTransition]
    internal static partial nuint FrameModuleOffset(nint frame);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_frame_func_name")]
    [SuppressGCTransition]
    internal static partial WasmByteVec* FrameFuncName(nint frame);

    [LibraryImport(LibraryName, EntryPoint = "wasmtime_frame_module_name")]
    [SuppressGCTransition]
    internal static partial WasmByteVec* FrameModuleName(nint frame);

    [LibraryImport(LibraryName, EntryPoint = "wasm_frame_vec_delete")]
    internal static partial void FrameVecDelete(ref WasmPtrVec frames);

    internal static string TakeErrorMessage(nint error)
    {
        if (error == 0)
        {
            return string.Empty;
        }

        try
        {
            ErrorMessage(error, out var msg);
            try
            {
                return ReadUtf8TrimmedNull(msg);
            }
            finally
            {
                ByteVecDelete(ref msg);
            }
        }
        finally
        {
            ErrorDelete(error);
        }
    }

    internal static string ReadUtf8(WasmByteVec* vec)
    {
        if (vec is null || vec->Data is null || vec->Size == 0)
        {
            return string.Empty;
        }

        var len = checked((int)vec->Size);
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(vec->Data, len));
    }

    internal static string ReadUtf8TrimmedNull(WasmByteVec vec)
    {
        if (vec.Data is null || vec.Size == 0)
        {
            return string.Empty;
        }

        var len = checked((int)vec.Size);
        if (len > 0 && vec.Data[len - 1] == 0)
        {
            len--;
        }

        return len == 0 ? string.Empty : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(vec.Data, len));
    }

    internal static nint CreateTrap(ReadOnlySpan<byte> utf8Message)
    {
        fixed (byte* ptr = utf8Message)
        {
            return TrapNew(ptr, (nuint)utf8Message.Length);
        }
    }

    internal static nint CreateFuncType(ReadOnlySpan<byte> paramKinds, ReadOnlySpan<byte> resultKinds)
    {
        WasmPtrVec paramVec;
        if (paramKinds.Length == 0)
        {
            ValtypeVecNewEmpty(out paramVec);
        }
        else
        {
            var paramPtrs = stackalloc nint[paramKinds.Length];
            for (var i = 0; i < paramKinds.Length; i++)
            {
                paramPtrs[i] = ValtypeNew(paramKinds[i]);
            }

            ValtypeVecNew(out paramVec, (nuint)paramKinds.Length, paramPtrs);
        }

        WasmPtrVec resultVec;
        if (resultKinds.Length == 0)
        {
            ValtypeVecNewEmpty(out resultVec);
        }
        else
        {
            var resultPtrs = stackalloc nint[resultKinds.Length];
            for (var i = 0; i < resultKinds.Length; i++)
            {
                resultPtrs[i] = ValtypeNew(resultKinds[i]);
            }

            ValtypeVecNew(out resultVec, (nuint)resultKinds.Length, resultPtrs);
        }

        return FunctypeNew(ref paramVec, ref resultVec);
    }

    internal static bool TryDefineFuncUnchecked(
        nint linker,
        ReadOnlySpan<byte> moduleUtf8,
        ReadOnlySpan<byte> nameUtf8,
        ReadOnlySpan<byte> paramKinds,
        ReadOnlySpan<byte> resultKinds,
        delegate* unmanaged[Cdecl]<nint, nint, WasmtimeValRaw*, nuint, nint> callback,
        nint data,
        out string? errorMessage)
    {
        var funcType = CreateFuncType(paramKinds, resultKinds);
        try
        {
            fixed (byte* modPtr = moduleUtf8)
            fixed (byte* namePtr = nameUtf8)
            {
                var err = LinkerDefineFuncUnchecked(
                    linker,
                    modPtr,
                    (nuint)moduleUtf8.Length,
                    namePtr,
                    (nuint)nameUtf8.Length,
                    funcType,
                    callback,
                    data,
                    null);
                if (err != 0)
                {
                    errorMessage = TakeErrorMessage(err);
                    return false;
                }

                errorMessage = null;
                return true;
            }
        }
        finally
        {
            FunctypeDelete(funcType);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsHandler(nint functype)
    {
        var p = FunctypeParams(functype);
        var r = FunctypeResults(functype);
        return p is not null
            && r is not null
            && p->Size == 0
            && r->Size == 1
            && ValtypeKind(r->Data[0]) == WasmtimeConstants.WasmValI32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsVoidToVoid(nint functype)
    {
        var p = FunctypeParams(functype);
        var r = FunctypeResults(functype);
        return p is not null && r is not null && p->Size == 0 && r->Size == 0;
    }
}
