using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.StdIntrinsics;

/// <summary>
/// Emits C11 host runtime shims for <c>std/net</c> (<c>Net</c>, <c>TcpListener</c>, <c>TcpStream</c>, <c>NetError</c>).
/// </summary>
internal sealed class CNetEmitter(CEmissionState state, CTypeEmitter types, CEnvEmitter envEmitter)
{
    private IrProgram Ir => state.Ir;

    public IrInterfaceDecl? FindNetInterface(string shortName) =>
        Ir.Interfaces.FirstOrDefault(i =>
            i.TypeArgs.Count == 0
            && IrMonomorphizer.IsStdNetKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == shortName);

    private IrInterfaceDecl? FindBytesInterface() =>
        Ir.Interfaces.FirstOrDefault(i =>
            i.TypeArgs.Count == 0
            && IrMonomorphizer.IsStdBytesKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == "Bytes");

    private IrErrorDecl? FindNetError() =>
        Ir.Errors.FirstOrDefault(e =>
            IrMonomorphizer.IsStdNetKey(e.CanonicalKey)
            && ModulePathHelper.ShortName(e.CanonicalKey) == "NetError");

    private IrDataDecl? FindSocketAddr() =>
        Ir.DataTypes.FirstOrDefault(d =>
            IrMonomorphizer.IsStdNetKey(d.CanonicalKey)
            && ModulePathHelper.ShortName(d.CanonicalKey) == "SocketAddr");

    public void EmitForwardDecls(StringBuilder sb)
    {
        var netIface = FindNetInterface("Net");
        var listenerIface = FindNetInterface("TcpListener");
        var streamIface = FindNetInterface("TcpStream");
        if (netIface is null && listenerIface is null && streamIface is null)
            return;

        sb.AppendLine("/* === std/net runtime shim declarations === */");
        if (streamIface is not null)
            sb.AppendLine($"extern const {types.VTableTypeName(streamIface)} sh_rt_tcp_stream_vt;");
        if (listenerIface is not null)
            sb.AppendLine($"extern const {types.VTableTypeName(listenerIface)} sh_rt_tcp_listener_vt;");
        if (netIface is not null)
            sb.AppendLine($"extern {netIface.MangledName} sh_rt_net;");
        sb.AppendLine();
    }

    public void EmitShims(StringBuilder sb)
    {
        var netIface = FindNetInterface("Net");
        var listenerIface = FindNetInterface("TcpListener");
        var streamIface = FindNetInterface("TcpStream");
        if (netIface is null && listenerIface is null && streamIface is null)
            return;

        var netErr = FindNetError();
        var sockAddr = FindSocketAddr();
        var bytesIface = FindBytesInterface();

        sb.AppendLine("/* === std/net runtime shims === */");
        if (netErr is not null)
            EmitNetErrorBuilder(sb, netErr);
        if (sockAddr is not null)
            EmitSocketAddrBuilder(sb, sockAddr);
        if (streamIface is not null)
            EmitTcpStreamShims(sb, streamIface, netErr, sockAddr, bytesIface);
        if (listenerIface is not null)
            EmitTcpListenerShims(sb, listenerIface, streamIface, netErr, sockAddr);
        if (netIface is not null)
            EmitNetShims(sb, netIface, listenerIface, streamIface, netErr);
        sb.AppendLine();
    }

    private void EmitNetErrorBuilder(StringBuilder sb, IrErrorDecl errDecl)
    {
        string errC = errDecl.MangledName;
        sb.AppendLine($"static {errC} sh_rt_make_net_error(ShardNetErrInfo* info) {{");
        sb.AppendLine($"    {errC} e = (({errC}){{ 0 }});");
        sb.AppendLine("    switch (info->kind) {");

        void Case(string rtKind, string variantName, string fieldMode)
        {
            var v = errDecl.Variants.FirstOrDefault(x => x.Name == variantName);
            if (v is null) return;
            sb.AppendLine($"        case {rtKind}:");
            sb.AppendLine($"            e.tag = {v.Tag};");
            if (fieldMode == "str" && v.Fields is [var sf])
            {
                sb.AppendLine($"            e.u.{v.MangledName}.{sf.MangledName} = info->msg ? shard_str_retain(info->msg) : shard_str_empty();");
            }
            else if (fieldMode == "io" && v.Fields.Count == 2)
            {
                sb.AppendLine($"            e.u.{v.MangledName}.{v.Fields[0].MangledName} = (int64_t)info->os_code;");
                sb.AppendLine($"            e.u.{v.MangledName}.{v.Fields[1].MangledName} = info->msg ? shard_str_retain(info->msg) : shard_str_empty();");
            }
            sb.AppendLine("            break;");
        }

        Case("SHARD_NET_ERR_ADDR_IN_USE", "AddressInUse", "str");
        Case("SHARD_NET_ERR_CONN_REFUSED", "ConnectionRefused", "str");
        Case("SHARD_NET_ERR_CONN_RESET", "ConnectionReset", "none");
        Case("SHARD_NET_ERR_BROKEN_PIPE", "BrokenPipe", "none");
        Case("SHARD_NET_ERR_TIMED_OUT", "TimedOut", "none");
        Case("SHARD_NET_ERR_CANCELLED", "Cancelled", "none");
        Case("SHARD_NET_ERR_HOST_NOT_FOUND", "HostNotFound", "str");
        Case("SHARD_NET_ERR_INVALID_ADDR", "InvalidAddress", "str");
        Case("SHARD_NET_ERR_CLOSED", "Closed", "none");
        Case("SHARD_NET_ERR_IO", "IoError", "io");

        sb.AppendLine("        default: break;");
        sb.AppendLine("    }");
        sb.AppendLine("    shard_net_err_release(info);");
        sb.AppendLine("    return e;");
        sb.AppendLine("}");
    }

    private void EmitSocketAddrBuilder(StringBuilder sb, IrDataDecl sockAddr)
    {
        var hostF = sockAddr.Fields.FirstOrDefault(f => f.Name == "host");
        var portF = sockAddr.Fields.FirstOrDefault(f => f.Name == "port");
        sb.AppendLine($"static {sockAddr.MangledName}* sh_rt_make_sockaddr(ShardString* host_owned, int64_t port) {{");
        sb.AppendLine($"    {sockAddr.MangledName}* a = ({sockAddr.MangledName}*)shard_alloc(sizeof({sockAddr.MangledName}), &{types.TypeInfoName(sockAddr.MangledName)});");
        if (hostF is not null)
            sb.AppendLine($"    a->{hostF.MangledName} = host_owned ? host_owned : shard_str_empty();");
        else
            sb.AppendLine("    shard_str_release(host_owned);");
        if (portF is not null)
            sb.AppendLine($"    a->{portF.MangledName} = port;");
        sb.AppendLine("    return a;");
        sb.AppendLine("}");
    }

    private void EmitTcpStreamShims(
        StringBuilder sb,
        IrInterfaceDecl streamIface,
        IrErrorDecl? netErr,
        IrDataDecl? sockAddr,
        IrInterfaceDecl? bytesIface)
    {
        var readM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "read");
        if (readM is not null && readM.ReturnType is IrResultType readRes && netErr is not null && bytesIface is not null)
        {
            string retC = types.CReturnType(readRes);
            string cancelP = readM.CapParams.Count > 0 ? $", {types.CType(readM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = readM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_tcp_read(void* self, int64_t maxBytes{cancelP}) {{");
            sb.AppendLine("    ShardBytesView* out = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_tcp_stream_read((ShardTcpStream*)self, maxBytes, {cancelA}, &out, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({bytesIface.MangledName}){{ (void*)out, &sh_rt_bytes_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var readExactM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "readExact");
        if (readExactM is not null && readExactM.ReturnType is IrResultType rexRes && netErr is not null && bytesIface is not null)
        {
            string retC = types.CReturnType(rexRes);
            string cancelP = readExactM.CapParams.Count > 0 ? $", {types.CType(readExactM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = readExactM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_tcp_readExact(void* self, int64_t count{cancelP}) {{");
            sb.AppendLine("    ShardBytesView* out = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_tcp_stream_read_exact((ShardTcpStream*)self, count, {cancelA}, &out, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({bytesIface.MangledName}){{ (void*)out, &sh_rt_bytes_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var writeM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "write");
        if (writeM is not null && writeM.ReturnType is IrResultType wRes && netErr is not null && bytesIface is not null)
        {
            string retC = types.CReturnType(wRes);
            string cancelP = writeM.CapParams.Count > 0 ? $", {types.CType(writeM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = writeM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_tcp_write(void* self, {bytesIface.MangledName} data{cancelP}) {{");
            sb.AppendLine("    int64_t written = 0; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_tcp_stream_write((ShardTcpStream*)self, (const ShardBytesView*)data.data, {cancelA}, &written, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = written }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var writeAllM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "writeAll");
        if (writeAllM is not null && writeAllM.ReturnType is IrResultType waRes && netErr is not null && bytesIface is not null)
        {
            string retC = types.CReturnType(waRes);
            string cancelP = writeAllM.CapParams.Count > 0 ? $", {types.CType(writeAllM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = writeAllM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_tcp_writeAll(void* self, {bytesIface.MangledName} data{cancelP}) {{");
            sb.AppendLine("    ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_tcp_stream_write_all((ShardTcpStream*)self, (const ShardBytesView*)data.data, {cancelA}, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        if (sockAddr is not null)
        {
            sb.AppendLine($"static {sockAddr.MangledName}* sh_rt_tcp_peerAddr(void* self) {{ ShardString* h = NULL; int64_t p = 0; shard_tcp_stream_peer_addr((ShardTcpStream*)self, &h, &p); return sh_rt_make_sockaddr(h, p); }}");
            sb.AppendLine($"static {sockAddr.MangledName}* sh_rt_tcp_localAddr(void* self) {{ ShardString* h = NULL; int64_t p = 0; shard_tcp_stream_local_addr((ShardTcpStream*)self, &h, &p); return sh_rt_make_sockaddr(h, p); }}");
        }

        var ndM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "setNoDelay");
        if (ndM is not null && ndM.ReturnType is IrResultType ndRes && netErr is not null)
        {
            string retC = types.CReturnType(ndRes);
            sb.AppendLine($"static {retC} sh_rt_tcp_setNoDelay(void* self, bool enabled) {{");
            sb.AppendLine("    ShardNetErrInfo err = { 0 };");
            sb.AppendLine("    int32_t rc = shard_tcp_stream_set_nodelay((ShardTcpStream*)self, enabled, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var swM = streamIface.Methods.FirstOrDefault(m => m.MethodName == "shutdownWrite");
        if (swM is not null && swM.ReturnType is IrResultType swRes && netErr is not null)
        {
            string retC = types.CReturnType(swRes);
            sb.AppendLine($"static {retC} sh_rt_tcp_shutdownWrite(void* self) {{");
            sb.AppendLine("    ShardNetErrInfo err = { 0 };");
            sb.AppendLine("    int32_t rc = shard_tcp_stream_shutdown_write((ShardTcpStream*)self, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        if (streamIface.Methods.Any(m => m.MethodName == "close"))
            sb.AppendLine("static void sh_rt_tcp_close(void* self) { shard_tcp_stream_close((ShardTcpStream*)self); }");
        if (streamIface.Methods.Any(m => m.MethodName == "isClosed"))
            sb.AppendLine("static bool sh_rt_tcp_isClosed(void* self) { return shard_tcp_stream_is_closed((ShardTcpStream*)self); }");

        ShardCEmitter.EmitSimpleVTable(sb, streamIface, types, "sh_rt_tcp_stream_vt", new Dictionary<string, string>
        {
            ["read"] = "sh_rt_tcp_read",
            ["readExact"] = "sh_rt_tcp_readExact",
            ["write"] = "sh_rt_tcp_write",
            ["writeAll"] = "sh_rt_tcp_writeAll",
            ["peerAddr"] = "sh_rt_tcp_peerAddr",
            ["localAddr"] = "sh_rt_tcp_localAddr",
            ["setNoDelay"] = "sh_rt_tcp_setNoDelay",
            ["shutdownWrite"] = "sh_rt_tcp_shutdownWrite",
            ["close"] = "sh_rt_tcp_close",
            ["isClosed"] = "sh_rt_tcp_isClosed"
        });
    }

    private void EmitTcpListenerShims(
        StringBuilder sb,
        IrInterfaceDecl listenerIface,
        IrInterfaceDecl? streamIface,
        IrErrorDecl? netErr,
        IrDataDecl? sockAddr)
    {
        var acceptM = listenerIface.Methods.FirstOrDefault(m => m.MethodName == "accept");
        if (acceptM is not null && acceptM.ReturnType is IrResultType accRes && netErr is not null && streamIface is not null)
        {
            string retC = types.CReturnType(accRes);
            string cancelP = acceptM.CapParams.Count > 0 ? $", {types.CType(acceptM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = acceptM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_tcpl_accept(void* self{cancelP}) {{");
            sb.AppendLine("    ShardTcpStream* s = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_tcp_listener_accept((ShardTcpListener*)self, {cancelA}, &s, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({streamIface.MangledName}){{ (void*)s, &sh_rt_tcp_stream_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        if (sockAddr is not null)
            sb.AppendLine($"static {sockAddr.MangledName}* sh_rt_tcpl_localAddr(void* self) {{ ShardString* h = NULL; int64_t p = 0; shard_tcp_listener_local_addr((ShardTcpListener*)self, &h, &p); return sh_rt_make_sockaddr(h, p); }}");

        if (listenerIface.Methods.Any(m => m.MethodName == "close"))
            sb.AppendLine("static void sh_rt_tcpl_close(void* self) { shard_tcp_listener_close((ShardTcpListener*)self); }");
        if (listenerIface.Methods.Any(m => m.MethodName == "isClosed"))
            sb.AppendLine("static bool sh_rt_tcpl_isClosed(void* self) { return shard_tcp_listener_is_closed((ShardTcpListener*)self); }");

        ShardCEmitter.EmitSimpleVTable(sb, listenerIface, types, "sh_rt_tcp_listener_vt", new Dictionary<string, string>
        {
            ["accept"] = "sh_rt_tcpl_accept",
            ["localAddr"] = "sh_rt_tcpl_localAddr",
            ["close"] = "sh_rt_tcpl_close",
            ["isClosed"] = "sh_rt_tcpl_isClosed"
        });
    }

    private void EmitNetShims(
        StringBuilder sb,
        IrInterfaceDecl netIface,
        IrInterfaceDecl? listenerIface,
        IrInterfaceDecl? streamIface,
        IrErrorDecl? netErr)
    {
        sb.AppendLine("ShardRcHeader sh_rt_net_obj = SHARD_RC_HEADER_IMMORTAL;");

        var listenM = netIface.Methods.FirstOrDefault(m => m.MethodName == "listen");
        if (listenM is not null && listenM.ReturnType is IrResultType lRes && netErr is not null && listenerIface is not null)
        {
            string retC = types.CReturnType(lRes);
            sb.AppendLine($"static {retC} sh_rt_net_listen(void* self, ShardString* host, int64_t port) {{");
            sb.AppendLine("    (void)self; ShardTcpListener* l = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine("    int32_t rc = shard_net_listen(host, port, false, &l, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({listenerIface.MangledName}){{ (void*)l, &sh_rt_tcp_listener_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var lrpM = netIface.Methods.FirstOrDefault(m => m.MethodName == "listenReusePort");
        if (lrpM is not null && lrpM.ReturnType is IrResultType lrpRes && netErr is not null && listenerIface is not null)
        {
            string retC = types.CReturnType(lrpRes);
            sb.AppendLine($"static {retC} sh_rt_net_listenReusePort(void* self, ShardString* host, int64_t port) {{");
            sb.AppendLine("    (void)self; ShardTcpListener* l = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine("    int32_t rc = shard_net_listen(host, port, true, &l, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({listenerIface.MangledName}){{ (void*)l, &sh_rt_tcp_listener_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var connectM = netIface.Methods.FirstOrDefault(m => m.MethodName == "connect");
        if (connectM is not null && connectM.ReturnType is IrResultType cRes && netErr is not null && streamIface is not null)
        {
            string retC = types.CReturnType(cRes);
            string cancelP = connectM.CapParams.Count > 0 ? $", {types.CType(connectM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = connectM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_net_connect(void* self, ShardString* host, int64_t port{cancelP}) {{");
            sb.AppendLine("    (void)self; ShardTcpStream* s = NULL; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_net_connect(host, port, {cancelA}, &s, &err);");
            sb.AppendLine($"    if (rc == SHARD_NET_OK) return ({retC}){{ .is_ok = true, .value = ({streamIface.MangledName}){{ (void*)s, &sh_rt_tcp_stream_vt }} }};");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            sb.AppendLine("}");
        }

        var resolveM = netIface.Methods.FirstOrDefault(m => m.MethodName == "resolve");
        if (resolveM is not null && resolveM.ReturnType is IrResultType rRes && netErr is not null)
        {
            string retC = types.CReturnType(rRes);
            string cancelP = resolveM.CapParams.Count > 0 ? $", {types.CType(resolveM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelA = resolveM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {retC} sh_rt_net_resolve(void* self, ShardString* host{cancelP}) {{");
            sb.AppendLine("    (void)self; ShardString** ips = NULL; int64_t count = 0; ShardNetErrInfo err = { 0 };");
            sb.AppendLine($"    int32_t rc = shard_net_resolve(host, {cancelA}, &ips, &count, &err);");
            sb.AppendLine($"    if (rc != SHARD_NET_OK) return ({retC}){{ .is_ok = false, .error = sh_rt_make_net_error(&err) }};");
            if (rRes.ValueType is IrInterfaceType listIface)
            {
                var addM = Ir.FindInterface(listIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "add");
                var ctor = envEmitter.EmitEmptyListCtor(listIface);
                if (ctor is not null && addM is not null)
                {
                    sb.AppendLine($"    {types.CType(listIface)} list = {ctor};");
                    sb.AppendLine("    for (int64_t i = 0; i < count; i++) {");
                    sb.AppendLine($"        list.vtable->{addM.MangledSlotName}(list.data, ips[i]);");
                    sb.AppendLine("        shard_str_release(ips[i]);");
                    sb.AppendLine("    }");
                    sb.AppendLine("    free(ips);");
                    sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = list }};");
                }
                else
                {
                    sb.AppendLine("    for (int64_t i = 0; i < count; i++) shard_str_release(ips[i]); free(ips);");
                    sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = {types.ZeroExpr(rRes.ValueType)} }};");
                }
            }
            else
            {
                sb.AppendLine("    for (int64_t i = 0; i < count; i++) shard_str_release(ips[i]); free(ips);");
                sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = {types.ZeroExpr(rRes.ValueType)} }};");
            }
            sb.AppendLine("}");
        }

        ShardCEmitter.EmitSimpleVTable(sb, netIface, types, "sh_rt_net_vt", new Dictionary<string, string>
        {
            ["listen"] = "sh_rt_net_listen",
            ["listenReusePort"] = "sh_rt_net_listenReusePort",
            ["connect"] = "sh_rt_net_connect",
            ["resolve"] = "sh_rt_net_resolve"
        });
        sb.AppendLine($"{netIface.MangledName} sh_rt_net = {{ (void*)&sh_rt_net_obj, &sh_rt_net_vt }};");
    }
}
