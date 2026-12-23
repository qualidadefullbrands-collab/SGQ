using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Xml.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);

var supabaseUrl = (builder.Configuration["SUPABASE_URL"] ?? "").TrimEnd('/');
var supabaseKey = builder.Configuration["SUPABASE_PUBLISHABLE_KEY"] ?? "";
var auditDocsUrl = (builder.Configuration["AUDIT_DOCS_URL"] ?? "https://app-sgq-docs.onrender.com").TrimEnd('/');

if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseKey))
    throw new InvalidOperationException("SUPABASE_URL e SUPABASE_PUBLISHABLE_KEY são obrigatórios.");

builder.Services.AddHttpClient("supabase", c => c.Timeout = TimeSpan.FromSeconds(75));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins("https://app-sgq.onrender.com", "http://localhost:5173", "http://127.0.0.1:5173")
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()
    .WithExposedHeaders("Content-Disposition")
    .SetPreflightMaxAge(TimeSpan.FromHours(12))));

var app = builder.Build();
app.UseCors();
// Per-request timings are measured without exposing process numbers or JWTs in logs.
app.Use(async(context,next)=>{
    var stopwatch=System.Diagnostics.Stopwatch.StartNew();
    context.Response.OnStarting(()=>{
        context.Response.Headers["Server-Timing"]=$"sgq;dur={stopwatch.Elapsed.TotalMilliseconds:F1}";
        return Task.CompletedTask;
    });
    await next();
    stopwatch.Stop();
    if(context.Request.Path.StartsWithSegments("/api") && stopwatch.ElapsedMilliseconds>1250)
        app.Logger.LogWarning("SGQ slow endpoint: {Method} {Endpoint} {DurationMs}ms HTTP {Status}",
            context.Request.Method,context.GetEndpoint()?.DisplayName??"/api",stopwatch.ElapsedMilliseconds,context.Response.StatusCode);
});
var userValidationCache=new ConcurrentDictionary<string,(string UserId,DateTimeOffset Until)>();
var batchLocks=Enumerable.Range(0,64).Select(_=>new SemaphoreSlim(1,1)).ToArray();

string Token(HttpRequest request)
{
    var raw = request.Headers.Authorization.ToString();
    if (!raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        throw new UnauthorizedAccessException("Authorization Bearer obrigatório.");
    return raw["Bearer ".Length..].Trim();
}

void ApplyAuth(HttpRequestMessage req, string token)
{
    req.Headers.TryAddWithoutValidation("apikey", supabaseKey);
    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
}

string EncodedPath(string path) =>
    string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

// Validate that a user-accessible private Storage object really exists BEFORE
// linking its path to a Word inspection. A prefix check alone can create
// dangling evidence rows and later 503s during report generation.
// HEAD is intentionally used to avoid downloading photos on the API server.
// Storage itself enforces SELECT RLS using the end user's Bearer token.
async Task<(bool Exists,int Status)> InspectionPhotoExists(
    HttpClient client,string token,string path)
{
    using var msg=new HttpRequestMessage(HttpMethod.Head,
        $"{supabaseUrl}/storage/v1/object/authenticated/inspecao-fotos/{EncodedPath(path)}");
    ApplyAuth(msg,token);
    using var response=await client.SendAsync(msg,HttpCompletionOption.ResponseHeadersRead);
    var valid=response.IsSuccessStatusCode && response.Content.Headers.ContentLength is not 0;
    return (valid,(int)response.StatusCode);
}

object Error(string message, string? detail = null) => new
{
    data = (object?)null,
    error = new { message, details = detail ?? "" },
    count = (long?)null
};


async Task<JsonElement?> RestAsync(
    HttpClient client,
    string token,
    HttpMethod method,
    string table,
    string query = "",
    object? body = null,
    string? prefer = null)
{
    var url = $"{supabaseUrl}/rest/v1/{table}" + (string.IsNullOrWhiteSpace(query) ? "" : "?" + query);
    using var msg = new HttpRequestMessage(method, url);
    ApplyAuth(msg, token);
    msg.Headers.TryAddWithoutValidation("Accept", "application/json");
    if (!string.IsNullOrWhiteSpace(prefer)) msg.Headers.TryAddWithoutValidation("Prefer", prefer);
    if (body is not null)
        msg.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    var watch = System.Diagnostics.Stopwatch.StartNew();
    using var res = await client.SendAsync(msg);
    var raw = await res.Content.ReadAsStringAsync();
    watch.Stop();
    if(watch.ElapsedMilliseconds>1600)
        app.Logger.LogWarning("SGQ slow Supabase query: {Method} {Table} {DurationMs} ms, HTTP {Status}",
            method.Method,table,watch.ElapsedMilliseconds,(int)res.StatusCode);
    if (!res.IsSuccessStatusCode)
        throw new InvalidOperationException($"{table}: HTTP {(int)res.StatusCode} - {raw}");

    if (string.IsNullOrWhiteSpace(raw)) return null;
    using var doc = JsonDocument.Parse(raw);
    return doc.RootElement.Clone();
}

async Task<string> CurrentUserId(HttpClient client, string token)
{
    // Supabase PostgREST still validates RLS on every data operation.
    // A short user-ID cache prevents successive UI requests from repeating /auth/v1/user.
    var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    if(userValidationCache.TryGetValue(fingerprint,out var cached)
        && cached.Until>DateTimeOffset.UtcNow)return cached.UserId;
    using var msg=new HttpRequestMessage(HttpMethod.Get,$"{supabaseUrl}/auth/v1/user");
    ApplyAuth(msg,token);
    using var res=await client.SendAsync(msg);
    var raw=await res.Content.ReadAsStringAsync();
    if(!res.IsSuccessStatusCode)throw new UnauthorizedAccessException("Sessão inválida ou expirada.");
    using var doc=JsonDocument.Parse(raw);
    var userId=doc.RootElement.GetProperty("id").GetString()??throw new UnauthorizedAccessException("Usuário inválido.");
    if(userValidationCache.Count>1000)userValidationCache.Clear();
    userValidationCache[fingerprint]=(userId,DateTimeOffset.UtcNow.AddSeconds(20));
    return userId;
}

async Task<(bool Completed,string UserId)> InspectionEditContext(HttpClient client,string token,string id)
{
    var userId=await CurrentUserId(client,token);
    var inspectionRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
        $"select=status&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
    var (inspection,found)=FirstRow(inspectionRows);
    if(!found)throw new InvalidOperationException("Inspeção não encontrada ou arquivada.");
    var status=inspection!.Value.GetProperty("status").GetString();
    if(status=="cancelada")throw new InvalidOperationException("Inspeções canceladas não podem ser editadas.");
    var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
        $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
    var (profile,authorized)=FirstRow(profileRows);
    if(!authorized || profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
        throw new UnauthorizedAccessException("Perfil sem permissão para alterar inspeções.");
    return (status=="concluida",userId);
}

async Task AuditCompletedInspectionEdit(HttpClient client,string token,string id,string actor,
    string action,object? before,object? after,bool needsReview=true)
{
    await RestAsync(client,token,HttpMethod.Post,"audit_log","",
        new {usuario_id=actor,entidade="inspecoes",entidade_id=id,acao=action,
            dados=new {antes=before,depois=after,registrado_em=DateTimeOffset.UtcNow}},"return=minimal");
    // O registro no audit_log basta: retificação não abre uma aprovação extra.
    // Invalida qualquer Word anterior, para a próxima geração refletir os ajustes.
    await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
        $"id=eq.{Uri.EscapeDataString(id)}",
        new {documento_gerado_em=(DateTimeOffset?)null,revisao_obrigatoria=false},
        "return=minimal");
}

(JsonElement? row, bool found) FirstRow(JsonElement? element)
{
    if (element is null || element.Value.ValueKind != JsonValueKind.Array || element.Value.GetArrayLength() == 0)
        return (null, false);
    return (element.Value[0].Clone(), true);
}

// An archived process must not leave its inspection or group active in operational screens.
// Filter results using the already-loaded active process IDs; this adds no database roundtrip.
List<JsonElement> OperationalInspections(JsonElement? activeProcesses, JsonElement? inspections)
{
    var activeIds = new HashSet<string>(StringComparer.Ordinal);
    if (activeProcesses?.ValueKind == JsonValueKind.Array)
        foreach (var process in activeProcesses.Value.EnumerateArray())
            if (process.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                activeIds.Add(id.GetString()!);

    var visible = new List<JsonElement>();
    if (inspections?.ValueKind != JsonValueKind.Array) return visible;
    foreach (var inspection in inspections.Value.EnumerateArray())
    {
        if (inspection.TryGetProperty("grupos_inspecao", out var group) &&
            group.ValueKind == JsonValueKind.Object &&
            group.TryGetProperty("processo_id", out var processId) &&
            processId.ValueKind == JsonValueKind.String &&
            !activeIds.Contains(processId.GetString() ?? "")) continue;
        visible.Add(inspection.Clone());
    }
    return visible;
}

// Retain standalone groups while omitting groups of soft-deleted processes.
List<JsonElement> OperationalGroups(JsonElement? groups)
{
    var visible = new List<JsonElement>();
    if (groups?.ValueKind != JsonValueKind.Array) return visible;
    foreach (var group in groups.Value.EnumerateArray())
    {
        // A recycled process code must not reopen groups from its prior archive.
        if (group.TryGetProperty("status", out var status) &&
            status.ValueKind == JsonValueKind.String &&
            status.GetString() == "cancelado") continue;
        if (group.TryGetProperty("processo_id", out var processId) &&
            processId.ValueKind == JsonValueKind.String)
        {
            if (!group.TryGetProperty("processos", out var process) ||
                process.ValueKind != JsonValueKind.Object ||
                (process.TryGetProperty("excluido_em", out var excluded) &&
                 excluded.ValueKind != JsonValueKind.Null)) continue;
        }
        visible.Add(group.Clone());
    }
    return visible;
}

(string Code, int Sample, int? Ac, int? Re) SamplingPlan(long lot, string level)
{
    if (lot <= 0) return ("", 0, null, null);

    var rows = new (long Min,long Max,string I,string II,string III,string S1,string S2,string S3,string S4)[] {
        (2,8,"A","A","B","A","A","A","A"),
        (9,15,"A","B","C","A","A","A","A"),
        (16,25,"B","C","D","A","A","B","B"),
        (26,50,"C","D","E","A","B","B","C"),
        (51,90,"C","E","F","B","B","C","C"),
        (91,150,"D","F","G","B","B","C","D"),
        (151,280,"E","G","H","B","C","D","E"),
        (281,500,"F","H","J","B","C","D","E"),
        (501,1200,"G","J","K","C","C","E","F"),
        (1201,3200,"H","K","L","C","D","E","G"),
        (3201,10000,"J","L","M","C","D","F","H"),
        (10001,35000,"K","M","N","C","D","F","J"),
        (35001,150000,"L","N","P","D","E","G","K"),
        (150001,500000,"M","P","Q","D","E","G","L"),
        (500001,long.MaxValue,"N","Q","R","D","E","H","M")
    };
    var sizes = new Dictionary<string,int> {
        ["A"]=2,["B"]=3,["C"]=5,["D"]=8,["E"]=13,["F"]=20,["G"]=32,["H"]=50,
        ["J"]=80,["K"]=125,["L"]=200,["M"]=315,["N"]=500,["P"]=800,["Q"]=1250,["R"]=2000
    };
    var acre = new Dictionary<string,(int Ac,int Re)> {
        ["A"]=(0,1),["B"]=(0,1),["C"]=(0,1),["D"]=(0,1),["E"]=(0,1),
        ["F"]=(1,2),["G"]=(1,2),["H"]=(2,3),["J"]=(3,4),["K"]=(5,6),
        ["L"]=(7,8),["M"]=(10,11),["N"]=(14,15),["P"]=(21,22),["Q"]=(21,22),["R"]=(21,22)
    };
    var row = rows.FirstOrDefault(x => lot >= x.Min && lot <= x.Max);
    var code = level switch {
        "II" => row.II,
        "III" => row.III,
        "S1" => row.S1,
        "S2" => row.S2,
        "S3" => row.S3,
        "S4" => row.S4,
        _ => row.I
    };
    var planned = sizes.TryGetValue(code ?? "", out var s) ? s : 0;
    var sample = (int)Math.Min((long)planned, lot);
    return acre.TryGetValue(code ?? "", out var ar) ? (code ?? "", sample, ar.Ac, ar.Re) : (code ?? "", sample, null, null);
}

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "sgq-api",
    architecture = "react -> aspnet -> supabase",
    utc = DateTimeOffset.UtcNow
}));

app.MapGet("/", () => Results.Ok(new
{
    status = "ok",
    service = "sgq-api"
}));
 
// Monitoring clients frequently probe with HEAD; answer without running application queries.
app.MapMethods("/",new[]{"HEAD"},()=>Results.Ok());
app.MapMethods("/health",new[]{"HEAD"},()=>Results.Ok());

app.MapGet("/health/word", async (IHttpClientFactory factory) =>
{
    try
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        var res=await factory.CreateClient("supabase").GetAsync($"{auditDocsUrl}/self-test");
        var body=await res.Content.ReadAsStringAsync();
        sw.Stop();
        return Results.Content(body,"application/json",Encoding.UTF8,(int)res.StatusCode);
    }
    catch(Exception e)
    {
        return Results.Json(new {status="error",service="sgq-word",error=e.Message},statusCode:500);
    }
});

// Validate state before any warehouse inspection change, including direct HTTP requests.
async Task<bool> WarehouseAuditWritable(HttpClient client,string token,string id)
{
    if(!Guid.TryParse(id,out _))return false;
    var rows=await RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes",
        $"select=id,status&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
    var (execution,found)=FirstRow(rows);
    return found && execution!.Value.TryGetProperty("status",out var status)
        && status.ValueKind==JsonValueKind.String
        && status.GetString() is ("em_andamento" or "revisao");
}

app.MapGet("/api/auditorias/bootstrap", async (HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var executions=RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes","select=*&excluido_em=is.null&order=criado_em.desc&limit=100");
        var templates=RestAsync(client,token,HttpMethod.Get,"auditoria_templates","select=rq_code,rq_version,arquivo_nome,storage_path,ativo&order=rq_code.asc");
        await Task.WhenAll(executions,templates);
        return Results.Ok(new {data=new {executions=executions.Result,templates=templates.Result},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar auditorias.",e.Message),statusCode:500);}
});

// Logical exclusion of warehouse inspections: keep all messages, answers, photos and Word documents.
app.MapPost("/api/auditorias/{id}/excluir", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    if(!Guid.TryParse(id,out _))
        return Results.Json(Error("Identificador da inspeção inválido."),statusCode:400);
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,profileExists)=FirstRow(profiles);
        var role=profileExists&&profile!.Value.TryGetProperty("perfil",out var roleValue)?roleValue.GetString():null;
        if(role is not ("administrador" or "gestor"))
            return Results.Json(Error("Somente administradores e gestores podem excluir inspeções do armazém."),statusCode:403);

        var changed=await RestAsync(client,token,HttpMethod.Patch,"auditoria_execucoes",
            $"id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&select=id,rq_code,titulo,status",
            new {excluido_em=DateTimeOffset.UtcNow,excluido_por=userId},"return=representation");
        var (record,deleted)=FirstRow(changed);
        if(!deleted)
            return Results.Json(Error("Inspeção não encontrada ou já excluída."),statusCode:404);
        try
        {
            await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                new {usuario_id=userId,entidade="auditoria_execucoes",entidade_id=id,
                    acao="exclusao_logica",dados=new {
                        rq_code=record!.Value.GetProperty("rq_code").GetString(),
                        titulo=record.Value.GetProperty("titulo").GetString(),
                        status_anterior=record.Value.GetProperty("status").GetString(),
                        excluido_em=DateTimeOffset.UtcNow
                    }},"return=minimal");
        }
        catch(Exception logError)
        {
            app.Logger.LogWarning(logError,"SGQ warehouse audit exclusion: separate audit_log entry failed for {AuditId}",id);
        }
        return Results.Ok(new {data=new {excluida=true,id},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e)
    {
        app.Logger.LogError(e,"SGQ failed to exclude warehouse inspection {AuditId}",id);
        return Results.Json(Error("Falha ao excluir inspeção do armazém."),statusCode:500);
    }
});

app.MapPost("/api/auditorias/criar", async (CreateAuditRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(string.IsNullOrWhiteSpace(input.RqCode)||string.IsNullOrWhiteSpace(input.RqVersion)||string.IsNullOrWhiteSpace(input.Titulo))
            return Results.Json(Error("RQ, versão e título são obrigatórios."),statusCode:400);

        var date=input.DataAvaliacao ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var created=await RestAsync(client,token,HttpMethod.Post,"auditoria_execucoes","select=*",
            new {
                rq_code=input.RqCode,
                rq_version=input.RqVersion,
                titulo=input.Titulo,
                data_avaliacao=date,
                mes_referencia=input.MesReferencia,
                responsavel_nome=input.ResponsavelNome,
                progresso_total=input.ProgressoTotal,
                progresso_concluido=0,
                resumo=new {origem="chat_mobile"}
            },"return=representation");
        var (execution,found)=FirstRow(created);
        if(!found) throw new InvalidOperationException("Falha ao criar auditoria.");
        var executionId=execution!.Value.GetProperty("id").GetString()!;

        const string intro="Avaliação Iniciada";
        await RestAsync(client,token,HttpMethod.Post,"auditoria_mensagens","",
            new {execucao_id=executionId,autor="assistente",texto=intro},"return=minimal");

        return Results.Ok(new {data=execution,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao iniciar auditoria.",e.Message),statusCode:500);}
});

app.MapGet("/api/auditorias/{id}/detalhe", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var executionTask=RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes",
            $"select=*&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var messagesTask=RestAsync(client,token,HttpMethod.Get,"auditoria_mensagens",$"select=*&execucao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        var answersTask=RestAsync(client,token,HttpMethod.Get,"auditoria_respostas",$"select=*&execucao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        var findingsTask=RestAsync(client,token,HttpMethod.Get,"auditoria_achados",$"select=*&execucao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        var objectsTask=RestAsync(client,token,HttpMethod.Get,"auditoria_objetos",$"select=*&execucao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        await Task.WhenAll(executionTask,messagesTask,answersTask,findingsTask,objectsTask);
        var (execution,found)=FirstRow(executionTask.Result);
        if(!found) return Results.Json(Error("Auditoria não encontrada."),statusCode:404);

        var photoUrls=new Dictionary<string,string?>();
        if(messagesTask.Result is {ValueKind:JsonValueKind.Array})
        {
            var paths=messagesTask.Result.Value.EnumerateArray()
                .Select(m=>m.TryGetProperty("foto_path",out var fp)&&fp.ValueKind==JsonValueKind.String?fp.GetString():null)
                .Where(path=>!string.IsNullOrWhiteSpace(path))
                .Distinct().ToArray();
            using var gate=new SemaphoreSlim(4);
            var signed=await Task.WhenAll(paths.Select(async path=>{
                await gate.WaitAsync();
                try
                {
                    using var sign=new HttpRequestMessage(HttpMethod.Post,
                        $"{supabaseUrl}/storage/v1/object/sign/auditoria-evidencias/{EncodedPath(path!)}");
                    ApplyAuth(sign,token);
                    sign.Content=JsonContent.Create(new {expiresIn=3600});
                    using var res=await client.SendAsync(sign);
                    if(!res.IsSuccessStatusCode)return (Path:path!,Url:(string?)null);
                    using var doc=JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    var root=doc.RootElement;
                    var url=root.TryGetProperty("signedURL",out var a)?a.GetString():
                        root.TryGetProperty("signedUrl",out var b)?b.GetString():null;
                    if(!string.IsNullOrWhiteSpace(url)&&url.StartsWith("/"))url=supabaseUrl+"/storage/v1"+url;
                    return (Path:path!,Url:url);
                }
                catch(Exception e)
                {
                    app.Logger.LogWarning(e,"SGQ warehouse photo signature failure");
                    return (Path:path!,Url:(string?)null);
                }
                finally{gate.Release();}
            }));
            foreach(var pair in signed)photoUrls[pair.Path]=pair.Url;
        }

        return Results.Ok(new {data=new {
            execution,
            messages=messagesTask.Result,
            answers=answersTask.Result,
            findings=findingsTask.Result,
            objects=objectsTask.Result,
            photoUrls
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao abrir auditoria.",e.Message),statusCode:500);}
});

app.MapPut("/api/auditorias/{id}/respostas/{itemKey}", async (string id,string itemKey,AuditAnswerRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(input.Resultado is not ("C" or "NC" or "NA"))
            return Results.Json(Error("Resultado inválido."),statusCode:400);
        if(!await WarehouseAuditWritable(client,token,id))
            return Results.Json(Error("Esta inspeção está concluída, excluída ou indisponível para edição."),statusCode:409);

        var saved=await RestAsync(client,token,HttpMethod.Post,"auditoria_respostas",
            "on_conflict=execucao_id,item_key,local_ref&select=*",
            new {
                execucao_id=id,
                item_key=itemKey,
                local_ref=input.LocalRef??"",
                resultado=input.Resultado,
                observacao=input.Observacao??"Registro manual do auditor",
                confianca=input.Confianca??1m,
                atualizado_em=DateTimeOffset.UtcNow
            },"resolution=merge-duplicates,return=representation");
        var (row,found)=FirstRow(saved);
        if(!found) throw new InvalidOperationException("Falha ao salvar resposta.");

        var all=await RestAsync(client,token,HttpMethod.Get,"auditoria_respostas",$"select=item_key&execucao_id=eq.{Uri.EscapeDataString(id)}");
        var done=all is {ValueKind:JsonValueKind.Array}
            ? all.Value.EnumerateArray().Select(x=>x.GetProperty("item_key").GetString()).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Count()
            : 0;
        var executionRows=await RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes",
            $"select=progresso_total,resumo&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (execution,ef)=FirstRow(executionRows);
        var currentTotal=ef&&execution!.Value.TryGetProperty("progresso_total",out var pt)&&pt.ValueKind==JsonValueKind.Number?pt.GetInt32():0;
        var total=input.ProgressoTotalEsperado>0?input.ProgressoTotalEsperado:Math.Max(currentTotal,done);
        await RestAsync(client,token,HttpMethod.Patch,"auditoria_execucoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {progresso_total=total,progresso_concluido=done,atualizado_em=DateTimeOffset.UtcNow},"return=minimal");

        return Results.Ok(new {data=new {resposta=row,progresso_concluido=done,progresso_total=total},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar resposta da auditoria.",e.Message),statusCode:500);}
});

// Manual warehouse forms. These endpoints never call LLM providers.
app.MapPost("/api/auditorias/{id}/registros", async (string id,AuditManualRecordRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!await WarehouseAuditWritable(client,token,id))
            return Results.Json(Error("Inspeção concluída ou indisponível para edição."),statusCode:409);
        if(string.IsNullOrWhiteSpace(input.Texto) && string.IsNullOrWhiteSpace(input.FotoPath))
            return Results.Json(Error("Informe uma observação ou anexe uma foto."),statusCode:400);
        var saved=await RestAsync(client,token,HttpMethod.Post,"auditoria_mensagens","select=*",
            new {
                execucao_id=id,autor="auditor",
                texto=string.IsNullOrWhiteSpace(input.Texto)?"Foto registrada.":input.Texto.Trim(),
                foto_path=input.FotoPath,foto_mime=input.FotoMime,
                metadata=new {modo="manual",local=input.Local,area=input.Area}
            },"return=representation");
        var (row,found)=FirstRow(saved);
        if(!found)throw new InvalidOperationException("Falha ao salvar registro manual.");
        return Results.Ok(new {data=row,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){app.Logger.LogError(e,"SGQ manual warehouse entry failed");
        return Results.Json(Error("Falha ao salvar observação ou evidência."),statusCode:500);}
});

app.MapPost("/api/auditorias/{id}/objetos", async (string id,AuditManualObjectRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!await WarehouseAuditWritable(client,token,id))
            return Results.Json(Error("Inspeção concluída ou indisponível para edição."),statusCode:409);
        if(input.Tipo is not ("extintor" or "hidrante") || string.IsNullOrWhiteSpace(input.Identificacao))
            return Results.Json(Error("Informe o tipo e a identificação do equipamento."),statusCode:400);
        var result=await RestAsync(client,token,HttpMethod.Post,"auditoria_objetos",
            "on_conflict=execucao_id,objeto_tipo,chave&select=*",
            new {
                execucao_id=id,objeto_tipo=input.Tipo,chave=input.Identificacao.Trim(),
                identificacao=input.Identificacao.Trim(),local_ref=input.Local,
                observacao=input.Observacao,
                status=input.Status is ("liberado" or "bloqueado")?input.Status:"pendente",
                dados=new {},criterios_nc=Array.Empty<string>(),atualizado_em=DateTimeOffset.UtcNow
            },"resolution=merge-duplicates,return=representation");
        var (row,found)=FirstRow(result);
        if(!found)throw new InvalidOperationException("Falha ao salvar equipamento.");
        return Results.Ok(new {data=row,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){app.Logger.LogError(e,"SGQ manual equipment entry failed");
        return Results.Json(Error("Falha ao salvar equipamento."),statusCode:500);}
});

// Old automated-classification endpoint intentionally disabled.
app.MapPost("/api/auditorias/{id}/mensagens", () =>
    Results.Json(Error("O fluxo por IA foi desativado. Utilize o preenchimento manual."),statusCode:410));

app.MapPost("/api/auditorias/{id}/concluir", async (string id,FinishAuditRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!await WarehouseAuditWritable(client,token,id))
            return Results.Json(Error("A inspeção já foi concluída ou não está disponível."),statusCode:409);
        var executionRows=await RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes",
            $"select=rq_code,progresso_total&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (execution,foundExecution)=FirstRow(executionRows);
        if(!foundExecution)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var rqCode=execution!.Value.TryGetProperty("rq_code",out var rq)?rq.GetString():"";
        var required=execution.Value.TryGetProperty("progresso_total",out var totalProp)&&totalProp.ValueKind==JsonValueKind.Number
            ?totalProp.GetInt32():0;
        var answers=await RestAsync(client,token,HttpMethod.Get,"auditoria_respostas",$"select=item_key&execucao_id=eq.{Uri.EscapeDataString(id)}");
        var findings=await RestAsync(client,token,HttpMethod.Get,"auditoria_achados",$"select=id&execucao_id=eq.{Uri.EscapeDataString(id)}");
        var objects=await RestAsync(client,token,HttpMethod.Get,"auditoria_objetos",$"select=id&execucao_id=eq.{Uri.EscapeDataString(id)}");
        int Count(JsonElement? v)=>v is {ValueKind:JsonValueKind.Array}?v.Value.GetArrayLength():0;
        var answered=answers is {ValueKind:JsonValueKind.Array}?
            answers.Value.EnumerateArray()
                .Where(x=>x.TryGetProperty("item_key",out var key)&&key.ValueKind==JsonValueKind.String)
                .Select(x=>x.GetProperty("item_key").GetString())
                .Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Count():0;
        if(required>0&&answered<required)
            return Results.Json(Error($"Ainda faltam {required-answered} itens para concluir o checklist."),statusCode:409);
        if(rqCode=="RQ014"&&Count(objects)==0)
            return Results.Json(Error("Identifique ao menos um extintor ou hidrante antes de concluir o RQ 014."),statusCode:409);
        var now=DateTimeOffset.UtcNow;
        var updated=await RestAsync(client,token,HttpMethod.Patch,"auditoria_execucoes",
            $"id=eq.{Uri.EscapeDataString(id)}&status=in.(em_andamento,revisao)&excluido_em=is.null&select=*",
            new {
                status="concluida",
                finalizado_em=now,
                atualizado_em=now,
                power_automate_status="aguardando_geracao_documento",
                resumo=new {
                    respostas=Count(answers),
                    achados=Count(findings),
                    objetos=Count(objects),
                    observacao_integracao="Word oficial será gerado antes do POST HTTP ao Power Automate."
                }
            },"return=representation");
        var (row,found)=FirstRow(updated);
        if(!found) throw new InvalidOperationException("Falha ao concluir auditoria.");
        return Results.Ok(new {data=row,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao concluir auditoria.",e.Message),statusCode:500);}
});

// First paint: profile and operational lists only.
app.MapGet("/api/app/bootstrap", async (HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileTask=RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=nome,perfil&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var processesTask=RestAsync(client,token,HttpMethod.Get,"processos",
            "select=id,codigo,cliente,nota_fiscal,origem,transporte,chegada_cd,data_processo,status,criado_em,it_versao_id&excluido_em=is.null&order=criado_em.desc");
        var inspectionsTask=RestAsync(client,token,HttpMethod.Get,"inspecoes",
            "select=id,numero,status,resultado,parametros_amostragem,tamanho_lote,tamanho_amostra,total_inspecionado,total_nao_conforme,nivel_inspecao,codigo_amostragem,criado_em,concluida_em,grupos_inspecao(id,nome,tipo,processo_id,subprocesso_codigo,nota_fiscal,origem,transporte,chegada_cd,processos(id,codigo,cliente,nota_fiscal,origem,transporte,chegada_cd,data_processo,status,criado_em,it_versao_id)),it_versoes(id,versao,instrucoes_trabalho(codigo,titulo))&excluido_em=is.null&order=criado_em.desc");
        await Task.WhenAll(profileTask,processesTask,inspectionsTask);
        var (profile,found)=FirstRow(profileTask.Result);
        if(!found)return Results.Json(Error("Usuário sem perfil autorizado no SGQ."),statusCode:403);
        return Results.Ok(new {data=new {
            profile,processes=processesTask.Result,
            inspections=OperationalInspections(processesTask.Result,inspectionsTask.Result)
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar o painel.",e.Message),statusCode:500);}
});


// Product links are loaded only when an inspection board/process view is opened.
app.MapGet("/api/app/inspection-items",async(HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var itemLinks=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            "select=grupo_inspecao_id,grupos_inspecao(tipo),processo_itens(id,codigo_cliente,quantidade,produtos(sku,nome))&limit=10000");
        return Results.Ok(new{data=new{itemLinks},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar os SKUs das inspeções.",e.Message),statusCode:500);}
});

// Read-only source for the Insights dashboard. All queries use the user's JWT
// so table RLS applies. Rows without an Omie PV snapshot are not extrapolated.
app.MapGet("/api/app/insights",async(HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var inspectionsTask=RestAsync(client,token,HttpMethod.Get,"inspecoes",
            "select=id,numero,status,resultado,criado_em,iniciada_em,concluida_em,total_inspecionado,total_nao_conforme,tamanho_amostra,grupo_inspecao_id,grupos_inspecao(id,processo_id,processos(id,codigo,cliente,excluido_em))&excluido_em=is.null&order=criado_em.desc&limit=1000");
        var linksTask=RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            "select=grupo_inspecao_id,processo_itens(id,codigo_cliente,quantidade,quantidade_pv,pv_numero,pv_fst,produtos(sku,nome))&limit=10000");
        await Task.WhenAll(inspectionsTask,linksTask);
        return Results.Ok(new{data=new{inspections=inspectionsTask.Result,links=linksTask.Result,
            maxInspections=1000},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar os Insights do SGQ.",e.Message),statusCode:500);}
});

app.MapGet("/api/app/catalogos", async (HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var its=RestAsync(client,token,HttpMethod.Get,"it_versoes",
            "select=id,versao,status,vigencia,nivel_inspecao_padrao,leitura_ia_status,arquivo_nome,arquivo_storage_path,origem_revisao_id,instrucoes_trabalho(codigo,titulo)&order=criado_em.desc");
        var groups=RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
            "select=id,nome,codigo,tipo,status,tamanho_lote_estatistico,processo_id,subprocesso_codigo,nota_fiscal,origem,transporte,chegada_cd,processos(codigo,cliente,excluido_em)&reclassificado_em=is.null&order=criado_em.desc");
        await Task.WhenAll(its,groups);
        return Results.Ok(new {data=new {itVersions=its.Result,groups=OperationalGroups(groups.Result)},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar instruções e grupos.",e.Message),statusCode:500);}
});

app.MapGet("/api/app/estoque", async (HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var samples=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",
            "select=id,codigo,descricao,endereco,lote,saldo,unidade_controle,qr_token,grupo_inspecao_id,inspecao_id,produto_id,sku,processo_referencia,data_chegada_referencia,nota_fiscal_referencia,cliente_referencia,observacao,origem_importacao,linha_origem,laudo_id,laudo_numero,laudo_storage_path,foto_cadastro_path,produto_foto_principal_path,data_inspecao_referencia&order=codigo.desc");
        return Results.Ok(new {data=new {samples},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar estoque.",e.Message),statusCode:500);}
});

// Atualização leve das listas: evita baixar estoque e ITs após cada exclusão ou mudança de status.
app.MapGet("/api/app/listas", async (HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var processes=RestAsync(client,token,HttpMethod.Get,"processos",
            "select=id,codigo,cliente,nota_fiscal,origem,transporte,chegada_cd,data_processo,status,criado_em,it_versao_id&excluido_em=is.null&order=criado_em.desc");
        var itemLinksTask=RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            "select=grupo_inspecao_id,processo_itens(id,codigo_cliente,produtos(sku,nome))&limit=10000");
        var inspections=RestAsync(client,token,HttpMethod.Get,"inspecoes",
            "select=id,numero,status,resultado,parametros_amostragem,tamanho_lote,tamanho_amostra,total_inspecionado,total_nao_conforme,nivel_inspecao,codigo_amostragem,criado_em,concluida_em,grupos_inspecao(id,nome,tipo,processo_id,subprocesso_codigo,nota_fiscal,origem,transporte,chegada_cd,processos(id,codigo,cliente,nota_fiscal,origem,transporte,chegada_cd,data_processo,status,criado_em,it_versao_id)),it_versoes(id,versao,instrucoes_trabalho(codigo,titulo))&excluido_em=is.null&order=criado_em.desc");
        await Task.WhenAll(processes,inspections);
        return Results.Ok(new{data=new{processes=processes.Result,
            inspections=OperationalInspections(processes.Result,inspections.Result)},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao atualizar as listas.",e.Message),statusCode:500);}
});

app.MapGet("/api/inspecoes/{id}/fotos/links", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var photosTask=RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",
            $"select=storage_path&inspecao_id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null");
        await photosTask;
        // Signed photo URLs are independent: fetch concurrently with a bounded fan-out.
        var photoUrls=new Dictionary<string,string?>();
        if(photosTask.Result is {ValueKind:JsonValueKind.Array})
        {
            var paths=photosTask.Result.Value.EnumerateArray()
                .Select(photo=>photo.TryGetProperty("storage_path",out var sp)&&sp.ValueKind==JsonValueKind.String?sp.GetString():null)
                .Where(path=>!string.IsNullOrWhiteSpace(path))
                .Distinct().ToArray();
            using var gate=new SemaphoreSlim(5);
            var signed=await Task.WhenAll(paths.Select(async path=>{
                await gate.WaitAsync();
                try
                {
                    using var sign=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/storage/v1/object/sign/inspecao-fotos/{EncodedPath(path!)}");
                    ApplyAuth(sign,token);
                    sign.Content=JsonContent.Create(new {expiresIn=3600});
                    using var response=await client.SendAsync(sign);
                    if(!response.IsSuccessStatusCode)return (Path:path!,Url:(string?)null);
                    var raw=await response.Content.ReadAsStringAsync();
                    using var doc=JsonDocument.Parse(raw);
                    var root=doc.RootElement;
                    var url=root.TryGetProperty("signedURL",out var s1)?s1.GetString():
                        root.TryGetProperty("signedUrl",out var s2)?s2.GetString():null;
                    if(!string.IsNullOrWhiteSpace(url)&&url.StartsWith("/"))url=supabaseUrl+"/storage/v1"+url;
                    return (Path:path!,Url:url);
                }
                catch{return (Path:path!,Url:(string?)null);}
                finally {gate.Release();}
            }));
            foreach(var pair in signed)photoUrls[pair.Path]=pair.Url;
        }

        return Results.Ok(new {data=new {photoUrls},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível obter as fotos.",e.Message),statusCode:500);}
});

// Fast first paint for an inspection: only its header and SKU rows.
app.MapGet("/api/inspecoes/{id}/resumo",async(string id,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var rowsTask=RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=*,grupos_inspecao(*,processos(*)),it_versoes(*,instrucoes_trabalho(*))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        Task<JsonElement?> ReadItems(string groupId)=>RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
                $"select=id,papel,quantidade_componente,unidades_por_conjunto,processo_itens(id,produto_id,lote,quantidade,codigo_cliente,quantidade_pv,pv_numero,pv_fst,material,capacidade,quantidade_por_caixa,caixas_recebidas,caixas_inspecionadas,distribuicao_caixas,produtos(id,sku,nome,foto_principal_path))&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
        var hint=request.Query["grupo"].ToString();
        var hintedItems=Guid.TryParse(hint,out _)?ReadItems(hint):null;
        var rows=await rowsTask;
        var (inspection,found)=FirstRow(rows);
        var groupId=found&&inspection!.Value.TryGetProperty("grupo_inspecao_id",out var groupProp)&&groupProp.ValueKind==JsonValueKind.String
            ?groupProp.GetString():null;
        JsonElement? items=null;
        if(hintedItems!=null){
            try{var candidate=await hintedItems;if(found&&groupId==hint)items=candidate;}
            catch when(!found||groupId!=hint){/* discard unrelated speculative request */}
        }
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(items==null&&!string.IsNullOrWhiteSpace(groupId))items=await ReadItems(groupId);
        return Results.Ok(new{data=new{inspecao=inspection.Value,items,loadedStages=Array.Empty<string>()},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar o resumo da inspeção.",e.Message),statusCode:500);}
});

// Checklist, dimensional, special tests, photos and retention load only when their stage is opened.
app.MapGet("/api/inspecoes/{id}/etapa/{stage}",async(string id,string stage,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var row=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=it_versao_id&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inspection,found)=FirstRow(row);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var itId=inspection!.Value.TryGetProperty("it_versao_id",out var itProp)&&itProp.ValueKind==JsonValueKind.String
            ?itProp.GetString():null;
        Task<JsonElement?> checklistTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> checkResultsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> paramsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> dimResultsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> dimConfigsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> testsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> testResultsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> photosTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> registersTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> ncsTask=Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> retainedTask=Task.FromResult<JsonElement?>(null);
        switch(stage.ToLowerInvariant()){
            case "verificacoes":
                checklistTask=string.IsNullOrWhiteSpace(itId)?Task.FromResult<JsonElement?>(null):
                    RestAsync(client,token,HttpMethod.Get,"it_checklist",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
                checkResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_checklist_resultados",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
                registersTask=RestAsync(client,token,HttpMethod.Get,"inspecao_registros",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=sequencia.asc");
                ncsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_nao_conformidades",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
                break;
            case "dimensionais":
                paramsTask=string.IsNullOrWhiteSpace(itId)?Task.FromResult<JsonElement?>(null):
                    RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
                dimResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_dimensionais",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
                dimConfigsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_dimensional_configuracoes",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
                break;
            case "testes":
                testsTask=string.IsNullOrWhiteSpace(itId)?Task.FromResult<JsonElement?>(null):
                    RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
                testResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_testes_resultados",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
                break;
            case "fotos":
                photosTask=RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&order=criado_em.asc");
                break;
            case "retencao":
                retainedTask=RestAsync(client,token,HttpMethod.Get,"amostras",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
                break;
            default:
                return Results.Json(Error("Etapa de inspeção inválida."),statusCode:400);
        }
        await Task.WhenAll(checklistTask,checkResultsTask,paramsTask,dimResultsTask,dimConfigsTask,
            testsTask,testResultsTask,photosTask,registersTask,ncsTask,retainedTask);
        return Results.Ok(new{data=new{
            checklist=checklistTask.Result,checklistResults=checkResultsTask.Result,
            @params=paramsTask.Result,dimResults=dimResultsTask.Result,dimConfigs=dimConfigsTask.Result,
            tests=testsTask.Result,testResults=testResultsTask.Result,photos=photosTask.Result,
            registers=registersTask.Result,ncs=ncsTask.Result,retained=retainedTask.Result
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar esta etapa da inspeção.",e.Message),statusCode:500);}
});

app.MapGet("/api/inspecoes/{id}/detalhe", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=*,grupos_inspecao(*,processos(*)),it_versoes(*,instrucoes_trabalho(*))&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var i=ins!.Value;
        var groupId=i.GetProperty("grupo_inspecao_id").GetString()!;
        var itId=i.TryGetProperty("it_versao_id",out var itProp)&&itProp.ValueKind==JsonValueKind.String?itProp.GetString():null;

        var itemsTask=RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            $"select=id,papel,quantidade_componente,unidades_por_conjunto,processo_itens(id,produto_id,lote,quantidade,codigo_cliente,quantidade_pv,pv_numero,pv_fst,material,capacidade,quantidade_por_caixa,caixas_recebidas,caixas_inspecionadas,distribuicao_caixas,produtos(id,sku,nome,foto_principal_path))&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
        var checklistTask=string.IsNullOrWhiteSpace(itId) ? Task.FromResult<JsonElement?>(null) : RestAsync(client,token,HttpMethod.Get,"it_checklist",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
        var checkResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_checklist_resultados",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var paramsTask=string.IsNullOrWhiteSpace(itId) ? Task.FromResult<JsonElement?>(null) : RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
        var dimResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_dimensionais",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var dimConfigsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_dimensional_configuracoes",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var testsTask=string.IsNullOrWhiteSpace(itId) ? Task.FromResult<JsonElement?>(null) : RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true&order=ordem.asc");
        var testResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_testes_resultados",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var photosTask=RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&order=criado_em.asc");
        var registersTask=RestAsync(client,token,HttpMethod.Get,"inspecao_registros",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=sequencia.asc");
        var ncsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_nao_conformidades",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        var retainedTask=RestAsync(client,token,HttpMethod.Get,"amostras",$"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}");

        await Task.WhenAll(itemsTask,checklistTask,checkResultsTask,paramsTask,dimResultsTask,dimConfigsTask,testsTask,testResultsTask,photosTask,registersTask,ncsTask,retainedTask);

        var photoUrls=new Dictionary<string,string?>(); // Lazy, see /fotos/links.

        return Results.Ok(new {
            data=new {
                inspecao=i,
                items=itemsTask.Result,
                checklist=checklistTask.Result,
                checklistResults=checkResultsTask.Result,
                @params=paramsTask.Result,
                dimResults=dimResultsTask.Result,
                dimConfigs=dimConfigsTask.Result,
                tests=testsTask.Result,
                testResults=testResultsTask.Result,
                photos=photosTask.Result,
                photoUrls,
                registers=registersTask.Result,
                ncs=ncsTask.Result,
                retained=retainedTask.Result
            },
            error=(object?)null
        });
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar inspeção.",e.Message),statusCode:500);}
});

app.MapGet("/api/me", async (HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token = Token(request);
        var msg = new HttpRequestMessage(HttpMethod.Get, $"{supabaseUrl}/auth/v1/user");
        ApplyAuth(msg, token);
        var res = await factory.CreateClient("supabase").SendAsync(msg);
        var raw = await res.Content.ReadAsStringAsync();
        return Results.Text(raw, "application/json", statusCode: (int)res.StatusCode);
    }
    catch (UnauthorizedAccessException e) { return Results.Json(Error(e.Message), statusCode: 401); }
});

// A IT é selecionada no FST principal. As notas fiscais são dos subprocessos.
app.MapPost("/api/processos/cadastrar", async (CreateParentProcessRequest input, HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token=Token(request);var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var code=(input.Codigo??"").Trim().ToUpperInvariant();
        if(code.StartsWith("FST",StringComparison.OrdinalIgnoreCase))code=code[3..].Trim();
        if(string.IsNullOrWhiteSpace(code)||code.Length>50||Regex.IsMatch(code,@"-[A-Z]$"))
            return Results.Json(Error("Cadastre somente o FST principal, sem sufixo de subprocesso."),statusCode:400);
        if(!Guid.TryParse(input.ItVersionId,out _))
            return Results.Json(Error("Selecione a IT oficial do processo principal."),statusCode:400);
        var versions=await RestAsync(client,token,HttpMethod.Get,"it_versoes",
            $"select=id&id=eq.{Uri.EscapeDataString(input.ItVersionId)}&limit=1");
        if(!FirstRow(versions).found)
            return Results.Json(Error("Versão da IT não localizada."),statusCode:422);
        var existing=await RestAsync(client,token,HttpMethod.Get,"processos",
            $"select=id&codigo=eq.{Uri.EscapeDataString(code)}&excluido_em=is.null&limit=1");
        if(FirstRow(existing).found)
            return Results.Json(Error("Este FST já existe. Abra-o para adicionar um subprocesso."),statusCode:409);
        var created=await RestAsync(client,token,HttpMethod.Post,"processos",
            "select=id,codigo,cliente,nota_fiscal,origem,transporte,chegada_cd,data_processo,status,criado_em,it_versao_id",
            new {
                codigo=code,cliente=string.IsNullOrWhiteSpace(input.Cliente)?null:input.Cliente.Trim(),
                nota_fiscal=(string?)null,it_versao_id=input.ItVersionId,
                origem=(string?)null,transporte=(string?)null,
                chegada_cd=(DateOnly?)null,data_processo=DateOnly.FromDateTime(DateTime.UtcNow),
                status="aberto",criado_por=userId
            },"return=representation");
        var (row,found)=FirstRow(created);
        if(!found)throw new InvalidOperationException("Não foi possível cadastrar FST.");
        return Results.Ok(new{data=row,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao cadastrar FST.",e.Message),statusCode:500);}
});

app.MapPut("/api/processos/{id}", async (string id,ProcessUpdateRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var changed=await RestAsync(factory.CreateClient("supabase"),token,HttpMethod.Patch,"processos",
            $"select=id&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null",
            new {cliente=input.Cliente,atualizado_em=DateTimeOffset.UtcNow},
            "return=representation");
        if(!FirstRow(changed).found)
            return Results.Json(Error("O FST não foi atualizado; confira suas permissões."),statusCode:409);
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao atualizar processo.",e.Message),statusCode:500);}
});

// Change the shared FST IT atomically and keep old inspection evidence.
app.MapPut("/api/processos/{id}/it", async (string id, ChangeProcessItRequest input,
    HttpRequest request,IHttpClientFactory factory) =>
{
    try
    {
        if(!Guid.TryParse(id,out _) || !Guid.TryParse(input.ItVersionId,out _))
            return Results.Json(Error("Selecione uma IT válida."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var changed=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_trocar_it_fst","",
            new {p_processo_id=id,p_it_versao_id=input.ItVersionId,p_confirmado=input.Confirmado});
        return Results.Ok(new {data=changed,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível trocar a IT do FST.",e.Message),statusCode:409);}
});

app.MapPost("/api/processos/{id}/excluir", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        // Single PostgreSQL transaction: archive the process, inspections, groups and
        // audit log together, or roll back everything. RLS and role checks are enforced
        // by the SECURITY INVOKER function (see Supabase migration).
        var rows=await RestAsync(factory.CreateClient("supabase"),token,
            HttpMethod.Post,"rpc/sgq_archive_process","",new {p_id=id});
        var (row,found)=FirstRow(rows);
        if (!found)return Results.Json(Error("Não foi possível concluir o arquivamento do processo."),statusCode:500);
        var data=row!.Value;
        return Results.Ok(new {data=new {
            ok=true,
            alreadyExcluded=!data.GetProperty("process_archived").GetBoolean(),
            inspectionsArchived=data.GetProperty("inspections_archived").GetInt32(),
            groupsArchived=data.GetProperty("groups_archived").GetInt32(),
            auditRecorded=true
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao excluir processo.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/reclassificar", async (string id,ReclassifyInspectionRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try{
        if(!Guid.TryParse(id,out var inspectionId))return Results.Json(Error("Inspeção inválida."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var result=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_reclassificar_inspecao","",new {
            p_inspecao_id=inspectionId,p_modo=input.Modo,p_selecionadas=input.Selecionadas??Array.Empty<Guid>(),
            p_unidades=input.Unidades??new Dictionary<string,int>(),p_it=input.ItVersionId,p_nivel=input.Nivel,
            p_confirmacao=input.Confirmacao,p_motivo=input.Motivo
        });
        if(result is not {ValueKind:JsonValueKind.Object})return Results.Json(Error("Resposta de reclassificação inválida."),statusCode:500);
        return Results.Ok(new {data=result,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(InvalidOperationException e){
        var index=e.Message.IndexOf(" - ",StringComparison.Ordinal);
        if(index>=0){
            try{
                using var doc=JsonDocument.Parse(e.Message[(index+3)..]);
                var root=doc.RootElement;
                var code=root.TryGetProperty("code",out var c)?c.GetString():null;
                var message=root.TryGetProperty("message",out var m)?m.GetString():null;
                if(code is "P0001" or "22023" or "42501" or "P0002")
                    return Results.Json(Error(message??"Reclassificação bloqueada."),statusCode:code=="42501"?403:code=="P0002"?404:409);
            }catch(JsonException){ }
        }
        return Results.Json(Error("Não foi possível reclassificar com segurança. Nenhuma alteração parcial é confirmada."),statusCode:500);
    }
    catch(Exception){return Results.Json(Error("Falha ao reclassificar. Confira o cadastro antes de tentar novamente."),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/excluir", async (string id,DeleteInspectionRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {excluido_em=DateTimeOffset.UtcNow,excluido_por=userId,status="cancelada"},"return=minimal");
        await RestAsync(client,token,HttpMethod.Post,"audit_log","",
            new {usuario_id=userId,entidade="inspecoes",entidade_id=id,acao="exclusao_logica",dados=new {numero=input.Numero}},"return=minimal");
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao excluir inspeção.",e.Message),statusCode:500);}
});

app.MapGet("/api/produtos/sugerir", async (string termo,string? origem,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var q=(termo??"").Trim();
        if(q.Length<2) return Results.Ok(new {data=Array.Empty<object>(),error=(object?)null});
        var client=factory.CreateClient("supabase");
        var escaped=q.Replace("*","").Replace(","," ").Trim();
        var filter=Uri.EscapeDataString($"(sku.ilike.*{escaped}*,nome.ilike.*{escaped}*)");
        var rows=await RestAsync(client,token,HttpMethod.Get,"produtos",
            $"select=id,sku,nome,foto_principal_path&or={filter}&order=sku.asc&limit=8");
        var local=rows is {ValueKind:JsonValueKind.Array}
            ? rows.Value.EnumerateArray().Select(x=>new {
                id=x.GetProperty("id").GetString(),
                sku=x.TryGetProperty("sku",out var sk)?sk.GetString():null,
                nome=x.TryGetProperty("nome",out var nm)?nm.GetString():null,
                origem="cache"
            }).ToList<object>()
            : new List<object>();

        var knownSkus=new HashSet<string>(
            local.Select(x=>(string?)x.GetType().GetProperty("sku")?.GetValue(x))
                .Where(x=>!string.IsNullOrWhiteSpace(x))
                .Select(x=>x!),
            StringComparer.OrdinalIgnoreCase);
        if(local.Count<5 && origem!="local")
        {
            using var fn=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/omie-produto");
            ApplyAuth(fn,token);
            fn.Content=JsonContent.Create(new {termo=q,modo="sugerir"});
            var res=await client.SendAsync(fn);
            if(res.IsSuccessStatusCode)
            {
                var raw=await res.Content.ReadAsStringAsync();
                try
                {
                    using var doc=JsonDocument.Parse(raw);
                    if(doc.RootElement.TryGetProperty("sugestoes",out var arr)&&arr.ValueKind==JsonValueKind.Array)
                    {
                        foreach(var item in arr.EnumerateArray())
                        {
                            var sku=item.TryGetProperty("codigo",out var sk)?sk.GetString():null;
                            var nome=item.TryGetProperty("descricao",out var nm)?nm.GetString():null;
                            if(string.IsNullOrWhiteSpace(sku)||knownSkus.Contains(sku)) continue;
                            local.Add(new {id=(string?)null,sku,nome,origem="omie"});
                            knownSkus.Add(sku);
                            if(local.Count>=8) break;
                        }
                    }
                } catch {}
            }
        }

        return Results.Ok(new {data=local.Take(8),error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao sugerir produtos.",e.Message),statusCode:500);}
});

app.MapPost("/api/produtos/consultar", async (ProductLookupRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var code=(input.Codigo??"").Trim();
        if(string.IsNullOrWhiteSpace(code)) return Results.Json(Error("Código do produto obrigatório."),statusCode:400);
        var client=factory.CreateClient("supabase");

        var fn=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/omie-produto");
        ApplyAuth(fn,token);
        fn.Content=JsonContent.Create(new {codigo=code});
        var fnRes=await client.SendAsync(fn);
        var raw=await fnRes.Content.ReadAsStringAsync();
        JsonElement omie;
        try{using var doc=JsonDocument.Parse(raw);omie=doc.RootElement.Clone();}
        catch{return Results.Json(Error("Resposta inválida da integração OMIE.",raw),statusCode:502);}

        if(!fnRes.IsSuccessStatusCode)
            return Results.Ok(new {data=new {found=false,error="integration_error",message=raw},error=(object?)null});

        if(omie.TryGetProperty("error",out var omieError)&&omieError.ValueKind==JsonValueKind.String)
        {
            var err=omieError.GetString();
            var msg=omie.TryGetProperty("message",out var me)&&me.ValueKind==JsonValueKind.String?me.GetString():"Falha ao consultar o OMIE.";
            return Results.Ok(new {data=new {found=false,error=err,message=msg},error=(object?)null});
        }

        var found=omie.TryGetProperty("found",out var fd)&&fd.ValueKind==JsonValueKind.True;
        var descricao=omie.TryGetProperty("descricao",out var de)&&de.ValueKind==JsonValueKind.String?de.GetString():null;
        if(!found||string.IsNullOrWhiteSpace(descricao))
        {
            object? suggestions=null;
            if(omie.TryGetProperty("sugestoes",out var sg)) suggestions=sg.Clone();
            return Results.Ok(new {data=new {found=false,error="not_found",message="Código não localizado no cadastro de produtos do OMIE.",sugestoes=suggestions},error=(object?)null});
        }

        var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
            $"select=id,foto_principal_path&sku=eq.{Uri.EscapeDataString(code)}&limit=1");
        var (product,pf)=FirstRow(productRows);
        string productId;
        string? photoPath=null;
        if(pf)
        {
            productId=product!.Value.GetProperty("id").GetString()!;
            if(product.Value.TryGetProperty("foto_principal_path",out var fp)&&fp.ValueKind==JsonValueKind.String) photoPath=fp.GetString();
            await RestAsync(client,token,HttpMethod.Patch,"produtos",$"id=eq.{Uri.EscapeDataString(productId)}",new {nome=descricao},"return=minimal");
        }
        else
        {
            var created=await RestAsync(client,token,HttpMethod.Post,"produtos","select=id,foto_principal_path",
                new {sku=code,nome=descricao},"return=representation");
            var (pr,createdFound)=FirstRow(created);
            if(!createdFound) throw new InvalidOperationException("Falha ao cadastrar produto local.");
            productId=pr!.Value.GetProperty("id").GetString()!;
            if(pr.Value.TryGetProperty("foto_principal_path",out var fp)&&fp.ValueKind==JsonValueKind.String) photoPath=fp.GetString();
        }

        string? photoUrl=null;
        if(!string.IsNullOrWhiteSpace(photoPath))
        {
            var sign=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/storage/v1/object/sign/produto-fotos/{EncodedPath(photoPath)}");
            ApplyAuth(sign,token);
            sign.Content=JsonContent.Create(new {expiresIn=3600});
            var signRes=await client.SendAsync(sign);
            if(signRes.IsSuccessStatusCode)
            {
                var signRaw=await signRes.Content.ReadAsStringAsync();
                using var signDoc=JsonDocument.Parse(signRaw);
                var root=signDoc.RootElement;
                photoUrl=root.TryGetProperty("signedURL",out var su)?su.GetString():
                    root.TryGetProperty("signedUrl",out var sl)?sl.GetString():null;
                if(!string.IsNullOrWhiteSpace(photoUrl)&&photoUrl.StartsWith("/")) photoUrl=supabaseUrl+"/storage/v1"+photoUrl;
            }
        }

        var hasNc=false;
        var itemRows=await RestAsync(client,token,HttpMethod.Get,"processo_itens",$"select=id&produto_id=eq.{Uri.EscapeDataString(productId)}");
        var itemIds=itemRows is {ValueKind:JsonValueKind.Array}
            ? itemRows.Value.EnumerateArray().Select(x=>x.GetProperty("id").GetString()).Where(x=>!string.IsNullOrWhiteSpace(x)).ToList()
            : [];
        if(itemIds.Count>0)
        {
            var inItems=string.Join(",",itemIds);
            var linkRows=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",$"select=grupo_inspecao_id&processo_item_id=in.({inItems})");
            var groupIds=linkRows is {ValueKind:JsonValueKind.Array}
                ? linkRows.Value.EnumerateArray().Select(x=>x.GetProperty("grupo_inspecao_id").GetString()).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().ToList()
                : [];
            if(groupIds.Count>0)
            {
                var inGroups=string.Join(",",groupIds);
                var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",$"select=id&grupo_inspecao_id=in.({inGroups})&excluido_em=is.null");
                var insIds=insRows is {ValueKind:JsonValueKind.Array}
                    ? insRows.Value.EnumerateArray().Select(x=>x.GetProperty("id").GetString()).Where(x=>!string.IsNullOrWhiteSpace(x)).ToList()
                    : [];
                if(insIds.Count>0)
                {
                    var inIns=string.Join(",",insIds);
                    var ncRows=await RestAsync(client,token,HttpMethod.Get,"inspecao_nao_conformidades",$"select=id&inspecao_id=in.({inIns})&limit=1");
                    hasNc=ncRows is {ValueKind:JsonValueKind.Array}&&ncRows.Value.GetArrayLength()>0;
                }
            }
        }

        return Results.Ok(new {data=new {
            found=true,
            descricao,
            productId,
            fotoPrincipalPath=photoPath,
            fotoPreview=photoUrl,
            hasNcHistory=hasNc,
            message=hasNc?"Produto confirmado no OMIE. Há histórico de NC; Nível II é recomendado.":"Produto confirmado no OMIE."
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao consultar produto.",e.Message),statusCode:500);}
});

decimal EffectiveReceived(CreateInspectionItem item)
{
    return Math.Max(0m,item.Quantidade);
}

// Every process item/SKU has its own warehouse distribution. Laboratory
// withdrawals are units only, including when older clients supply box counts.
List<BoxDistribution>? NormalizeComponentDistribution(CreateInspectionItem item)
{
    if (item.DistribuicaoCaixas is not {Count:>0}) return null;
    var normalized=new List<BoxDistribution>();
    decimal laboratoryUnits=0m;
    foreach(var group in item.DistribuicaoCaixas)
    {
        var tipo=(group.Tipo??"").Trim().ToLowerInvariant();
        if(tipo is "laboratorio" or "retida" or "retencao")
        {
            if(group.Unidades>0m)
                laboratoryUnits+=group.Unidades*(group.Caixas>0m?group.Caixas:1m);
            continue;
        }
        if(group.Caixas<=0m || group.Unidades<=0m) continue;
        normalized.Add(new BoxDistribution {
            Tipo=tipo is "fracionada"?"fracionada":"padrao",
            Caixas=group.Caixas,Unidades=group.Unidades
        });
    }
    if(laboratoryUnits>0m)
        normalized.Add(new BoxDistribution {
            Tipo="laboratorio",Caixas=0m,Unidades=laboratoryUnits
        });
    return normalized.Count>0?normalized:null;
}

// Quantity per box is the quantity sent to warehousing, after lab withdrawal.
// The normalised standard box overrides a stale quantity from the original receipt.
decimal? OperationalUnitsPerBox(CreateInspectionItem item)
{
    var standard=NormalizeComponentDistribution(item)?.FirstOrDefault(x=>x.Tipo=="padrao"&&x.Caixas>0m&&x.Unidades>0m);
    return standard!=null?standard.Unidades:
        item.QuantidadePorCaixa is >0m?item.QuantidadePorCaixa:null;
}

// One source of truth for the statistical plan: item quantities are explicit
// when supplied; otherwise derive warehouse boxes from the saved distribution.
// Laboratory withdrawals contain units, not boxes, and must be excluded.
decimal OperationalBoxesReceived(CreateInspectionItem item)
{
    if(item.CaixasRecebidas>0m) return item.CaixasRecebidas;
    return NormalizeComponentDistribution(item)?
        .Where(x=>x.Tipo is "padrao" or "fracionada")
        .Sum(x=>x.Caixas) ?? 0m;
}

decimal BoxesToEvaluate(decimal received)
{
    var boxes=(int)Math.Floor(received);
    if(boxes<=0)return 0m;
    if(boxes<=2)return boxes;
    if(boxes<=6)return 3m;
    if(boxes<=12)return 4m;
    if(boxes<=20)return 5m;
    if(boxes<=30)return 6m;
    if(boxes<=42)return 7m;
    if(boxes<=56)return 8m;
    return Math.Min(boxes,(int)Math.Ceiling(Math.Sqrt(boxes+1d)));
}

decimal OperationalBoxesToEvaluate(CreateInspectionItem item)
{
    return item.CaixasInspecionadas>0m
        ?item.CaixasInspecionadas
        :BoxesToEvaluate(OperationalBoxesReceived(item));
}

bool InvalidOperationalUnits(IEnumerable<CreateInspectionItem>? rows)
{
    return (rows??[]).Any(item =>
        item.Quantidade<0m || item.CaixasRecebidas<0m || item.CaixasInspecionadas<0m ||
        item.UnidadesPorConjunto<0m || (item.QuantidadePorCaixa??0m)<0m ||
        (item.DistribuicaoCaixas?.Any(b=>b.Caixas<0m || b.Unidades<0m)??false) ||
        item.CaixasRecebidas!=decimal.Truncate(item.CaixasRecebidas) ||
        item.CaixasInspecionadas!=decimal.Truncate(item.CaixasInspecionadas) ||
        item.Quantidade!=decimal.Truncate(item.Quantidade) ||
        (item.QuantidadePorCaixa.HasValue && item.QuantidadePorCaixa.Value!=decimal.Truncate(item.QuantidadePorCaixa.Value)) ||
        item.UnidadesPorConjunto!=decimal.Truncate(item.UnidadesPorConjunto) ||
        (item.DistribuicaoCaixas?.Any(b => b.Caixas!=decimal.Truncate(b.Caixas) ||
            b.Unidades!=decimal.Truncate(b.Unidades))??false));
}

// Verify the exact value stored in both inspection item tables before reporting success.
async Task<bool> OperationalQuantitiesPersisted(
    HttpClient client,string token,string groupId,IEnumerable<CreateInspectionItem> submitted)
{
    var expected=submitted.Where(x=>!string.IsNullOrWhiteSpace(x.ProcessoItemId))
        .ToDictionary(x=>x.ProcessoItemId!,x=>EffectiveReceived(x),StringComparer.OrdinalIgnoreCase);
    if(expected.Count==0)return true;
    var stored=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
        $"select=processo_item_id,quantidade_componente,processo_itens(id,quantidade)&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
    if(stored is not {ValueKind:JsonValueKind.Array})return false;
    var verified=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach(var link in stored.Value.EnumerateArray())
    {
        if(!link.TryGetProperty("processo_item_id",out var key) || key.ValueKind!=JsonValueKind.String)continue;
        var id=key.GetString()!;
        if(!expected.TryGetValue(id,out var quantity))continue;
        if(!link.TryGetProperty("quantidade_componente",out var component)
            || component.ValueKind!=JsonValueKind.Number || component.GetDecimal()!=quantity)return false;
        if(!link.TryGetProperty("processo_itens",out var item) || item.ValueKind!=JsonValueKind.Object
            || !item.TryGetProperty("quantidade",out var storedQty)
            || storedQty.ValueKind!=JsonValueKind.Number || storedQty.GetDecimal()!=quantity)return false;
        verified.Add(id);
    }
    return verified.Count==expected.Count;
}

app.MapPost("/api/inspecoes/criar", async (CreateInspectionRequest input, HttpRequest request, IHttpClientFactory factory) =>
    input.CriarIndependentes
        ? await CreateIndependentInspectionBatch(input,request,factory)
        : await CreateInspectionSingle(input,request,factory));

string StableInspectionId(string seed)=>new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(seed))[..16]).ToString();

async Task<IResult> CreateInspectionSingle(CreateInspectionRequest input,HttpRequest request,IHttpClientFactory factory)
{
    try
    {
        var token = Token(request);
        var client = factory.CreateClient("supabase");
        var userId = await CurrentUserId(client, token);

        if(InvalidOperationalUnits(input.Itens))
            return Results.Json(Error("Caixas, peças e unidades precisam ser números inteiros. Registre caixas fracionadas separadamente."),statusCode:400);
        var startNow=input.Iniciar;
        // Stable submission token allows a safe retry if the HTTP response is lost.
        var requestId=Guid.TryParse(input.RequestId,out var parsedRequestId)?parsedRequestId.ToString("N"):null;
        if(requestId!=null)
        {
            var previous=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
                $"select=id,numero,grupo_inspecao_id,status,parametros_amostragem&parametros_amostragem->>request_id=eq.{requestId}&excluido_em=is.null&order=criado_em.asc");
            var (existing,alreadyCreated)=FirstRow(previous);
            if(alreadyCreated)
            {
                var firstParams=existing!.Value.GetProperty("parametros_amostragem");
                if(input.BatchFingerprint!=null&&(!firstParams.TryGetProperty("batch_fingerprint",out var oldFingerprint)||oldFingerprint.GetString()!=input.BatchFingerprint))
                    return Results.Json(Error("O cadastro original deste SKU não corresponde à tentativa atual."),statusCode:409);
                // Uma inspeção por conjunto: um request_id sempre corresponde a um registro.
                // Gravações antigas por SKU permanecem intactas para reconciliação, sem reuso neste fluxo.
                if(firstParams.ValueKind==JsonValueKind.Object
                    &&firstParams.TryGetProperty("lote_sequencial",out var legacyBatch)
                    &&legacyBatch.ValueKind==JsonValueKind.String)
                    return Results.Json(Error("Esta tentativa pertence ao formato antigo, com inspeções separadas por SKU. Atualize o cadastro antes de repetir a operação."),statusCode:409);
                return Results.Ok(new {data=new {
                    id=existing!.Value.GetProperty("id").GetString(),
                    numero=existing.Value.GetProperty("numero").GetString(),
                    grupo_inspecao_id=existing.Value.GetProperty("grupo_inspecao_id").GetString(),
                    replay=true
                },error=(object?)null});
            }
        }

        var processCodeRaw = (input.Codigo ?? "").Trim();
        var processCode = string.IsNullOrWhiteSpace(processCodeRaw)
            ? $"TMP-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}"
            : processCodeRaw;
        var inspectionDate = input.DataInspecao ?? DateOnly.FromDateTime(DateTime.UtcNow);
        if(input.ChegadaCd.HasValue && inspectionDate<input.ChegadaCd.Value)
            return Results.Json(Error("A data da inspeção não pode ser anterior à chegada ao CD."),statusCode:400);
        var items = (input.Itens ?? [])
            .Where(x =>
                !string.IsNullOrWhiteSpace(x.Sku) ||
                !string.IsNullOrWhiteSpace(x.Nome) ||
                !string.IsNullOrWhiteSpace(x.Lote) ||
                !string.IsNullOrWhiteSpace(x.Material) ||
                !string.IsNullOrWhiteSpace(x.Capacidade) ||
                x.Quantidade > 0 ||
                (x.QuantidadePorCaixa ?? 0) > 0 ||
                x.CaixasRecebidas > 0 ||
                x.CaixasInspecionadas > 0 ||
                !string.IsNullOrWhiteSpace(x.FotoPrincipalPath) ||
                (x.DistribuicaoCaixas?.Count ?? 0) > 0)
            .ToList();

        // Uma inspeção por entrada. Mais de um SKU na entrada exige um conjunto declarado.
        // Produtos independentes precisam de entradas distintas, com laudos próprios.
        var distinctSkuCount=items.Select(x=>(x.Sku??"").Trim().ToUpperInvariant())
            .Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Count();
        if(distinctSkuCount>1&&!input.EhConjunto)
            return Results.Json(Error("Existem vários SKUs nesta entrada. Marque Conjunto de componentes ou crie uma Nova Entrada para cada produto independente."),statusCode:400);
        var statisticalLot = items
            .Select(x => (long)Math.Floor(EffectiveReceived(x) / Math.Max(x.UnidadesPorConjunto <= 0 ? 1m : x.UnidadesPorConjunto, 0.000001m)))
            .Where(x => x > 0)
            .DefaultIfEmpty(1)
            .Min();

        var level = string.IsNullOrWhiteSpace(input.InspectionLevel) ? "I" : input.InspectionLevel;
        var plan = SamplingPlan(statisticalLot, level);

        var byId=!string.IsNullOrWhiteSpace(input.ProcessoId);
        if(byId&&!Guid.TryParse(input.ProcessoId,out _))
            return Results.Json(Error("Processo principal inválido."),statusCode:400);
        var existingProcessRows=await RestAsync(client,token,HttpMethod.Get,"processos",
            $"select=id,codigo,it_versao_id,excluido_em&{(byId?"id":"codigo")}=eq.{Uri.EscapeDataString(byId?input.ProcessoId!:processCode)}&limit=1");
        var (existingProcess,hasProcess)=FirstRow(existingProcessRows);
        if(byId&&!hasProcess)
            return Results.Json(Error("FST principal não localizado."),statusCode:404);
        string processId;
        string effectiveIt=input.ItVersionId?.Trim()??"";
        if(hasProcess)
        {
            var process=existingProcess!.Value;
            if(process.TryGetProperty("excluido_em",out var deleted)&&deleted.ValueKind!=JsonValueKind.Null)
                return Results.Json(Error("Processo arquivado não pode receber subprocessos."),statusCode:409);
            processId=process.GetProperty("id").GetString()!;
            var parentIt=process.TryGetProperty("it_versao_id",out var version)&&version.ValueKind==JsonValueKind.String
                ?version.GetString():null;
            if(!string.IsNullOrWhiteSpace(parentIt))
            {
                // A IT do FST é o padrão inicial. Cada entrada pode selecionar outra IT.
                if(string.IsNullOrWhiteSpace(effectiveIt))effectiveIt=parentIt!;
            }
            else if(!string.IsNullOrWhiteSpace(effectiveIt))
            {
                if(!Guid.TryParse(effectiveIt,out _))
                    return Results.Json(Error("IT inválida."),statusCode:400);
                await RestAsync(client,token,HttpMethod.Patch,"processos",
                    $"id=eq.{Uri.EscapeDataString(processId)}",
                    new {it_versao_id=effectiveIt,atualizado_em=DateTimeOffset.UtcNow},"return=minimal");
            }
            await RestAsync(client,token,HttpMethod.Patch,"processos",
                $"id=eq.{Uri.EscapeDataString(processId)}",
                new {status="em_inspecao",atualizado_em=DateTimeOffset.UtcNow},"return=minimal");
        }
        else
        {
            if(!Guid.TryParse(effectiveIt,out _))
                return Results.Json(Error("Selecione a IT do FST principal antes do subprocesso."),statusCode:400);
            var created=await RestAsync(client,token,HttpMethod.Post,"processos","select=id",
                new {
                    codigo=processCode,cliente=string.IsNullOrWhiteSpace(input.Cliente)?null:input.Cliente.Trim(),
                    nota_fiscal=(string?)null,
                    origem=(string?)null,transporte=(string?)null,
                    chegada_cd=(DateOnly?)null,it_versao_id=effectiveIt,
                    status="em_inspecao",data_processo=inspectionDate,criado_por=userId
                },"return=representation");
            var (row,found)=FirstRow(created);
            if(!found)throw new InvalidOperationException("Falha ao criar FST.");
            processId=row!.Value.GetProperty("id").GetString()!;
        }
        if(startNow&&string.IsNullOrWhiteSpace(effectiveIt))
            return Results.Json(Error("FST principal sem IT definida."),statusCode:409);
        var groupsRows=await RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
            $"select=id,codigo,subprocesso_codigo&processo_id=eq.{Uri.EscapeDataString(processId)}");
        var groups=groupsRows is {ValueKind:JsonValueKind.Array}
            ?groupsRows.Value.EnumerateArray().ToList():new List<JsonElement>();
        var reservedGroupId=input.BatchId!=null?StableInspectionId(requestId+"|group"):Guid.NewGuid().ToString();
        var reservedGroup=groups.FirstOrDefault(x=>x.GetProperty("id").GetString()==reservedGroupId);
        var groupCodes=groups.Select(x=>x.GetProperty("codigo").GetString()??"")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupIndex=1;
        while(groupCodes.Contains($"G{groupIndex:00}"))groupIndex++;
        var groupCode=$"G{groupIndex:00}";
        var usedSubs=groups.Where(x=>x.TryGetProperty("subprocesso_codigo",out var v)&&v.ValueKind==JsonValueKind.String)
            .Select(x=>x.GetProperty("subprocesso_codigo").GetString()??"").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var subCode=(input.SubprocessoCodigo??"").Trim().ToUpperInvariant();
        if(string.IsNullOrWhiteSpace(subCode))
            subCode=Enumerable.Range(65,26).Select(n=>((char)n).ToString())
                .FirstOrDefault(c=>!usedSubs.Contains(c))??"";
        if(reservedGroup.ValueKind==JsonValueKind.Object)
            subCode=reservedGroup.GetProperty("subprocesso_codigo").GetString()??"";
        if(subCode.Length!=1||subCode[0]<'A'||subCode[0]>'Z')
            return Results.Json(Error("Subprocesso deve ter uma letra de A a Z."),statusCode:400);
        if(reservedGroup.ValueKind!=JsonValueKind.Object&&usedSubs.Contains(subCode))
            return Results.Json(Error($"O subprocesso {subCode} já existe neste FST."),statusCode:409);
        var nonEmptyNames = items.Select(x => (x.Nome ?? "").Trim()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var groupName = nonEmptyNames.Count > 0 ? string.Join(" + ", nonEmptyNames) : "Inspeção em preenchimento";
        var isComponentSet = input.EhConjunto && distinctSkuCount > 1;

        var createdGroup = reservedGroup.ValueKind==JsonValueKind.Object?null:
            await RestAsync(client, token, HttpMethod.Post, "grupos_inspecao", "select=id",
            new {
                id=reservedGroupId,
                processo_id = processId,
                codigo = groupCode,
                subprocesso_codigo = subCode,
                nota_fiscal = string.IsNullOrWhiteSpace(input.NotaFiscal)?null:input.NotaFiscal.Trim(),
                origem = string.IsNullOrWhiteSpace(input.Origem)?null:input.Origem.Trim(),
                transporte = string.IsNullOrWhiteSpace(input.Transporte)?null:input.Transporte.Trim(),
                chegada_cd = input.ChegadaCd,
                nome = groupName,
                tipo = isComponentSet ? "kit_componentes" : "individual",
                tamanho_lote_estatistico = Math.Max(1, statisticalLot),
                status = "em_inspecao"
            }, "return=representation");
        var (groupRow, groupFound) = FirstRow(createdGroup);
        if (!groupFound&&reservedGroup.ValueKind!=JsonValueKind.Object) throw new InvalidOperationException("Falha ao criar grupo de inspeção.");
        var groupId = reservedGroupId;

        string? firstItemId = null;
        var itemIndex = 0;
        foreach (var item in items)
        {
            itemIndex++;
            var effectiveQuantity=EffectiveReceived(item);
            var normalizedSku = string.IsNullOrWhiteSpace(item.Sku)
                ? $"TMP-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}"
                : item.Sku.Trim();
            var normalizedName = string.IsNullOrWhiteSpace(item.Nome) ? "Produto em preenchimento" : item.Nome.Trim();

            var productRows = await RestAsync(client, token, HttpMethod.Get, "produtos",
                $"select=id,nome,foto_principal_path&sku=eq.{Uri.EscapeDataString(normalizedSku)}&limit=1");
            var (productRow, productFound) = FirstRow(productRows);
            string productId;

            if (productFound)
            {
                productId = productRow!.Value.GetProperty("id").GetString()!;
                var existingName = productRow.Value.TryGetProperty("nome", out var en) && en.ValueKind == JsonValueKind.String
                    ? en.GetString()
                    : null;
                await RestAsync(client, token, HttpMethod.Patch, "produtos",
                    $"id=eq.{Uri.EscapeDataString(productId)}",
                    new {
                        nome = string.IsNullOrWhiteSpace(item.Nome) ? existingName : normalizedName,
                        foto_principal_path = string.IsNullOrWhiteSpace(item.FotoPrincipalPath)
                            ? (productRow.Value.TryGetProperty("foto_principal_path", out var fp) && fp.ValueKind != JsonValueKind.Null ? fp.GetString() : null)
                            : item.FotoPrincipalPath
                    }, "return=minimal");
            }
            else
            {
                var productCreated = await RestAsync(client, token, HttpMethod.Post, "produtos", "select=id",
                    new {
                        sku = normalizedSku,
                        nome = normalizedName,
                        foto_principal_path = string.IsNullOrWhiteSpace(item.FotoPrincipalPath) ? null : item.FotoPrincipalPath
                    }, "return=representation");
                var (pr, pf) = FirstRow(productCreated);
                if (!pf) throw new InvalidOperationException($"Falha ao cadastrar produto {normalizedSku}.");
                productId = pr!.Value.GetProperty("id").GetString()!;
            }

            var reservedItemId=input.BatchId!=null?StableInspectionId(requestId+"|item|"+itemIndex):Guid.NewGuid().ToString();
            var itemCreated = await RestAsync(client, token, HttpMethod.Post, "processo_itens",
                input.BatchId!=null?"on_conflict=id&select=id":"select=id",
                new {
                    id=reservedItemId,
                    processo_id = processId,
                    produto_id = productId,
                    codigo_cliente = string.IsNullOrWhiteSpace(item.Sku)?null:item.Sku.Trim(),
                    quantidade_pv = item.QuantidadePv,
                    pv_numero = string.IsNullOrWhiteSpace(item.NumeroPedidoPv)?null:item.NumeroPedidoPv.Trim(),
                    pv_fst = string.IsNullOrWhiteSpace(item.FstPv)?null:item.FstPv.Trim(),
                    lote = string.IsNullOrWhiteSpace(item.Lote) ? null : item.Lote.Trim(),
                    material = string.IsNullOrWhiteSpace(item.Material) ? null : item.Material.Trim(),
                    capacidade = string.IsNullOrWhiteSpace(item.Capacidade) ? null : item.Capacidade.Trim(),
                    quantidade = effectiveQuantity,
                    quantidade_por_caixa = OperationalUnitsPerBox(item),
                    caixas_recebidas = OperationalBoxesReceived(item)>0?(decimal?)OperationalBoxesReceived(item):null,
                    caixas_inspecionadas = OperationalBoxesToEvaluate(item)>0?(decimal?)OperationalBoxesToEvaluate(item):null,
                    distribuicao_caixas = NormalizeComponentDistribution(item)
                }, input.BatchId!=null?"resolution=ignore-duplicates,return=representation":"return=representation");
            var (ir, inf) = FirstRow(itemCreated);
            if(!inf&&input.BatchId!=null){
                var recovered=await RestAsync(client,token,HttpMethod.Get,"processo_itens",
                    $"select=id&processo_id=eq.{Uri.EscapeDataString(processId)}&produto_id=eq.{Uri.EscapeDataString(productId)}&id=eq.{reservedItemId}");
                (ir,inf)=FirstRow(recovered);
            }
            if (!inf) throw new InvalidOperationException($"Falha ao cadastrar item {normalizedSku}.");
            var itemId = ir!.Value.GetProperty("id").GetString()!;
            firstItemId ??= itemId;

            await RestAsync(client, token, HttpMethod.Post, "grupo_inspecao_itens", input.BatchId!=null?"on_conflict=id":"",
                new {
                    id=input.BatchId!=null?StableInspectionId(requestId+"|link|"+itemIndex):Guid.NewGuid().ToString(),
                    grupo_inspecao_id = groupId,
                    processo_item_id = itemId,
                    quantidade_componente = effectiveQuantity,
                    unidades_por_conjunto = item.UnidadesPorConjunto <= 0 ? 1m : item.UnidadesPorConjunto
                }, input.BatchId!=null?"resolution=ignore-duplicates,return=minimal":"return=minimal");
        }

        if(!string.IsNullOrWhiteSpace(effectiveIt))
            await RestAsync(client,token,HttpMethod.Post,"grupo_inspecao_its",input.BatchId!=null?"on_conflict=id":"",
                new {id=input.BatchId!=null?StableInspectionId(requestId+"|it"):Guid.NewGuid().ToString(),grupo_inspecao_id=groupId,it_versao_id=effectiveIt,principal=true},input.BatchId!=null?"resolution=ignore-duplicates,return=minimal":"return=minimal");

        var inspectionNumber = $"INS-{DateTime.UtcNow.Year}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var totalBoxesReceived = items.Sum(OperationalBoxesReceived);
        var totalBoxesInspect = items.Sum(OperationalBoxesToEvaluate);

        var createdInspection = await RestAsync(client, token, HttpMethod.Post, "inspecoes", "select=id",
            new {
                id=input.BatchId!=null?StableInspectionId(requestId+"|inspection"):Guid.NewGuid().ToString(),
                numero = inspectionNumber,
                processo_item_id = firstItemId,
                grupo_inspecao_id = groupId,
                it_versao_id = effectiveIt,
                status = startNow ? "em_andamento" : "aberta",
                resultado = "pendente",
                tamanho_lote = statisticalLot,
                tamanho_amostra = plan.Sample,
                limite_aceitacao = plan.Ac,
                limite_rejeicao = plan.Re,
                nivel_inspecao = level,
                nivel_inspecao_origem = "it",
                regime_inspecao = "normal",
                tipo_plano = "simples",
                codigo_amostragem = plan.Code,
                nqa_critico = 0.40m,
                nqa_grave = 1.50m,
                nqa_toleravel = 4.00m,
                caixas_recebidas = totalBoxesReceived > 0 ? (decimal?)totalBoxesReceived : null,
                caixas_avaliar = totalBoxesInspect > 0 ? (decimal?)totalBoxesInspect : null,
                data_inspecao = inspectionDate,
                responsavel_id = userId,
                iniciada_em = startNow ? DateTimeOffset.UtcNow : (DateTimeOffset?)null,
                observacao_interna = string.IsNullOrWhiteSpace(input.ObservacaoInterna) ? null : input.ObservacaoInterna.Trim(),
                parametros_amostragem = new {
                    fonte = "backend_dotnet",
                    regra_caixas = "informada_por_item",
                    versao = "2026-10",
                    modo_teste = true,
                    somente_it_obrigatoria = true,
                    modelo_inspecao=isComponentSet?"conjunto":"individual",
                    quantidade_skus=items.Count,
                    request_id=requestId,
                    batch_id=input.BatchId,
                    batch_fingerprint=input.BatchFingerprint,
                    batch_sku_set=input.BatchSkuSet,
                    batch_sku_count=input.BatchSkuCount
                }
            }, "return=representation");

        var (inspectionRow, inspectionFound) = FirstRow(createdInspection);
        if (!inspectionFound) throw new InvalidOperationException("Falha ao criar inspeção.");
        var inspectionId = inspectionRow!.Value.GetProperty("id").GetString()!;
        return Results.Ok(new {
            data = new {
                id = inspectionId,
                numero = inspectionNumber,
                processo_id = processId,
                grupo_inspecao_id = groupId,
                status = startNow ? "em_andamento" : "aberta",
                plano = new { codigo = plan.Code, amostra = plan.Sample, ac = plan.Ac, re = plan.Re, lote = statisticalLot }
            },
            error = (object?)null
        });
    }
    catch (UnauthorizedAccessException e)
    {
        return Results.Json(Error(e.Message), statusCode: 401);
    }
    catch (Exception e)
    {
        return Results.Json(Error("Falha ao criar inspeção no backend.", e.Message), statusCode: 500);
    }
}

// Independent SKUs use the same creation engine, with a stable ID for each SKU.
// The caderno/Word remains consolidated by parent FST. Each entry keeps its own IT,
// sampling plan, evidence and result. No existing inspection is regrouped.
async Task<IResult> CreateIndependentInspectionBatch(CreateInspectionRequest input,HttpRequest request,IHttpClientFactory factory)
{
    SemaphoreSlim? gate=null;
    try{
        if(input.EhConjunto || !Guid.TryParse(input.RequestId,out var batchGuid) ||
           (string.IsNullOrWhiteSpace(input.Codigo)&&string.IsNullOrWhiteSpace(input.ProcessoId)))
            return Results.Json(Error("Confirme produtos independentes, FST e identificador do cadastro."),statusCode:400);
        if(InvalidOperationalUnits(input.Itens) || input.Itens.Any(x=>string.IsNullOrWhiteSpace(x.Sku)))
            return Results.Json(Error("Informe o código de cada SKU e confira as quantidades inteiras."),statusCode:400);
        var groups=input.Itens.GroupBy(x=>x.Sku.Trim().ToUpperInvariant()).ToArray();
        if(groups.Length<2 || groups.Length>26)
            return Results.Json(Error("O cadastro em lote exige de 2 a 26 SKUs distintos."),statusCode:400);
        if(string.IsNullOrWhiteSpace(input.ProcessoId)&&!Regex.IsMatch(input.Codigo.Trim(),@"^(FST)?[0-9]+$",RegexOptions.IgnoreCase))
            return Results.Json(Error("Informe um FST numérico válido antes de criar as entradas independentes."),statusCode:400);
        if(!Guid.TryParse(input.ItVersionId,out _) ||
           groups.Any(g=>input.ItPorSku?.TryGetValue(g.Key,out var version)==true && !Guid.TryParse(version,out _)))
            return Results.Json(Error("Confirme a IT aplicável a cada SKU antes de salvar."),statusCode:400);
        if(input.ChegadaCd.HasValue && (input.DataInspecao??DateOnly.FromDateTime(DateTime.UtcNow))<input.ChegadaCd.Value)
            return Results.Json(Error("A data da inspeção não pode ser anterior à chegada ao CD."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var batchId=batchGuid.ToString("N");
        var lockSlot=batchLocks[Math.Abs(batchGuid.GetHashCode()%batchLocks.Length)];
        await lockSlot.WaitAsync(request.HttpContext.RequestAborted);
        gate=lockSlot;
        var skuSet=string.Join("|",groups.Select(g=>g.Key).OrderBy(x=>x,StringComparer.Ordinal));
        var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        var versionIds=new[]{input.ItVersionId}.Concat(groups.Select(g=>input.ItPorSku?.TryGetValue(g.Key,out var it)==true?it:input.ItVersionId))
            .Select(x=>Guid.Parse(x).ToString()).Distinct().ToArray();
        var versionRows=await RestAsync(client,token,HttpMethod.Get,"it_versoes",$"select=id&id=in.({string.Join(",",versionIds)})");
        if(versionRows is not {ValueKind:JsonValueKind.Array} || versionRows.Value.GetArrayLength()!=versionIds.Length)
            return Results.Json(Error("Uma das ITs selecionadas não está disponível."),statusCode:400);
        var saved=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,grupo_inspecao_id,parametros_amostragem&parametros_amostragem->>batch_id=eq.{batchId}&excluido_em=is.null");
        var savedRows=saved is {ValueKind:JsonValueKind.Array}?saved.Value.EnumerateArray().ToArray():Array.Empty<JsonElement>();
        if(savedRows.Any(row=>!row.GetProperty("parametros_amostragem").TryGetProperty("batch_fingerprint",out var old) ||
            old.GetString()!=fingerprint))
            return Results.Json(Error("Este cadastro já foi iniciado. Retome os mesmos dados para evitar duplicação; retifique as entradas salvas separadamente."),statusCode:409);
        var byId=!string.IsNullOrWhiteSpace(input.ProcessoId);
        var parentRows=await RestAsync(client,token,HttpMethod.Get,"processos",
            $"select=id,codigo,excluido_em&{(byId?"id":"codigo")}=eq.{Uri.EscapeDataString(byId?input.ProcessoId!:input.Codigo.Trim())}&limit=1");
        var (parent,found)=FirstRow(parentRows);
        if(byId&&!found)return Results.Json(Error("FST principal não localizado."),statusCode:404);
        if(found){
            if(!Regex.IsMatch(parent!.Value.GetProperty("codigo").GetString()??"",@"^(FST)?[0-9]+$",RegexOptions.IgnoreCase))
                return Results.Json(Error("O FST existente não possui código numérico válido para o laudo."),statusCode:409);
            if(parent.Value.TryGetProperty("excluido_em",out var deleted)&&deleted.ValueKind!=JsonValueKind.Null)
                return Results.Json(Error("Processo arquivado não pode receber entradas."),statusCode:409);
            var existing=await RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
                $"select=id,subprocesso_codigo&processo_id=eq.{Uri.EscapeDataString(parent.Value.GetProperty("id").GetString()!)}");
            var used=existing is {ValueKind:JsonValueKind.Array}?existing.Value.EnumerateArray()
                .Select(x=>x.TryGetProperty("subprocesso_codigo",out var sub)&&sub.ValueKind==JsonValueKind.String?sub.GetString():"")
                .Where(x=>!string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase):new HashSet<string?>(StringComparer.OrdinalIgnoreCase);
            var reservedIds=groups.Select(g=>StableInspectionId(Guid.Parse(StableInspectionId(batchId+"|"+g.Key)).ToString("N")+"|group")).ToHashSet();
            var reservedCount=existing is {ValueKind:JsonValueKind.Array}?existing.Value.EnumerateArray().Count(x=>reservedIds.Contains(x.GetProperty("id").GetString()??"")):0;
            if(used.Count+groups.Length-Math.Max(savedRows.Length,reservedCount)>26)
                return Results.Json(Error("O FST não possui letras de entrada suficientes para todos os SKUs."),statusCode:409);
        }
        var created=new List<JsonElement>();
        for(var index=0;index<groups.Length;index++){
            var group=groups[index];
            var key=SHA256.HashData(Encoding.UTF8.GetBytes(batchId+"|"+group.Key));
            var child=new CreateInspectionRequest {
                Codigo=input.Codigo,ProcessoId=input.ProcessoId,SubprocessoCodigo=null,
                EhConjunto=false,Iniciar=input.Iniciar&&index==0,
                RequestId=new Guid(key[..16]).ToString(),
                BatchId=batchId,BatchFingerprint=fingerprint,BatchSkuSet=skuSet,BatchSkuCount=groups.Length,
                Cliente=input.Cliente,NotaFiscal=input.NotaFiscal,Origem=input.Origem,Transporte=input.Transporte,
                ChegadaCd=input.ChegadaCd,DataInspecao=input.DataInspecao,
                ItVersionId=input.ItPorSku?.TryGetValue(group.Key,out var it)==true?it:input.ItVersionId,
                InspectionLevel=input.NivelPorSku?.TryGetValue(group.Key,out var level)==true?level:input.InspectionLevel,
                ObservacaoInterna=input.ObservacaoInterna,Itens=group.ToList()
            };
            foreach(var item in child.Itens)item.UnidadesPorConjunto=1;
            var result=await CreateInspectionSingle(child,request,factory);
            var status=(result as IStatusCodeHttpResult)?.StatusCode??200;
            var json=JsonSerializer.SerializeToElement((result as IValueHttpResult)?.Value);
            if(status>=400 || json.ValueKind!=JsonValueKind.Object || !json.TryGetProperty("data",out var data) || data.ValueKind!=JsonValueKind.Object){
                var reason=json.ValueKind==JsonValueKind.Object&&json.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object&&error.TryGetProperty("message",out var message)?message.GetString():"Falha no cadastro.";
                return Results.Json(Error($"{created.Count} de {groups.Length} inspeções confirmadas. {reason} Retente o mesmo cadastro sem alterar os dados; as inspeções já confirmadas não serão duplicadas."),statusCode:status>=400?status:500);
            }
            created.Add(data);
        }
        return Results.Ok(new{data=new{id=created[0].GetProperty("id").GetString(),inspecoes=created,quantidade=created.Count},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao preparar as inspeções independentes.",e.Message),statusCode:500);}
    finally{gate?.Release();}
}

// Fast, authorized numeric-only save for the all-SKU operational grid.
// Avoid Omie/catalog lookups and per-item product updates for unchanged SKUs.
app.MapPut("/api/inspecoes/{id}/quantidades", async (string id, EditInspectionDataRequest input,
    HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inspeção inválida."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=grupo_inspecao_id,status,nivel_inspecao&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var wasConcluded=ins!.Value.GetProperty("status").GetString()=="concluida";
        if(ins.Value.GetProperty("status").GetString()=="cancelada")
            return Results.Json(Error("Esta inspeção está cancelada."),statusCode:409);
        var groupId=ins.Value.GetProperty("grupo_inspecao_id").GetString()!;
        var groupItems=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            $"select=processo_item_id,processo_itens(id,quantidade,quantidade_por_caixa,caixas_recebidas,caixas_inspecionadas,distribuicao_caixas)&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
        var allowed=groupItems is {ValueKind:JsonValueKind.Array}
            ? groupItems.Value.EnumerateArray()
                .Where(x=>x.TryGetProperty("processo_item_id",out var p)&&p.ValueKind==JsonValueKind.String)
                .Select(x=>x.GetProperty("processo_item_id").GetString()!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items=input.Itens??[];
        if(items.Count!=allowed.Count || items.Count==0
            || items.Any(x=>!Guid.TryParse(x.ProcessoItemId,out _) || !allowed.Contains(x.ProcessoItemId!))
            || items.Select(x=>x.ProcessoItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=items.Count)
            return Results.Json(Error("A lista de produtos mudou. Atualize a inspeção antes de salvar."),statusCode:409);
        if(items.Any(x=>x.Quantidade<0 || x.CaixasRecebidas<0 || x.CaixasInspecionadas<0 ||
            x.UnidadesPorConjunto<=0 || (x.QuantidadePorCaixa??0)<0 ||
            (x.DistribuicaoCaixas?.Any(g=>g.Caixas<0||g.Unidades<0)??false)))
            return Results.Json(Error("As quantidades e caixas devem ser válidas e não negativas."),statusCode:400);

        if(InvalidOperationalUnits(items))
            return Results.Json(Error("Caixas e peças devem ser números inteiros; use a coluna de caixas fracionadas."),statusCode:400);
        // Parallelism is bounded to avoid saturating PostgREST on large kits.
        using var gate=new SemaphoreSlim(4);
        await Task.WhenAll(items.Select(async item=>{
            await gate.WaitAsync();
            try{
                var effectiveQuantity=EffectiveReceived(item);
                await Task.WhenAll(
                    RestAsync(client,token,HttpMethod.Patch,"processo_itens",
                        $"id=eq.{Uri.EscapeDataString(item.ProcessoItemId!)}",
                        new {
                            quantidade=effectiveQuantity,quantidade_por_caixa=OperationalUnitsPerBox(item),
                            caixas_recebidas=OperationalBoxesReceived(item)>0?(decimal?)OperationalBoxesReceived(item):null,
                            caixas_inspecionadas=OperationalBoxesToEvaluate(item)>0?(decimal?)OperationalBoxesToEvaluate(item):null,
                            distribuicao_caixas=NormalizeComponentDistribution(item)
                        },"return=minimal"),
                    RestAsync(client,token,HttpMethod.Patch,"grupo_inspecao_itens",
                        $"grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}&processo_item_id=eq.{Uri.EscapeDataString(item.ProcessoItemId!)}",
                        new {unidades_por_conjunto=item.UnidadesPorConjunto,quantidade_componente=effectiveQuantity},"return=minimal")
                );
            }finally{gate.Release();}
        }));
        if(!await OperationalQuantitiesPersisted(client,token,groupId,items))
            return Results.Json(Error("A quantidade gravada diverge do valor informado. Atualize a inspeção e confira os valores antes de tentar novamente."),statusCode:409);
        var lots=items.Select(x=>{
            var per=x.UnidadesPorConjunto>0?x.UnidadesPorConjunto:1m;
            return (long)Math.Floor(EffectiveReceived(x)/per);
        }).Where(x=>x>0).ToArray();
        var lot=lots.Length>0?lots.Min():1;
        var level=ins.Value.GetProperty("nivel_inspecao").ValueKind==JsonValueKind.String
            ? ins.Value.GetProperty("nivel_inspecao").GetString()??"I":"I";
        var plan=SamplingPlan(lot,level);
        var totalBoxes=items.Sum(OperationalBoxesReceived);
        var totalInspect=items.Sum(OperationalBoxesToEvaluate);
        await Task.WhenAll(
            RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",$"id=eq.{Uri.EscapeDataString(groupId)}",
                new {tamanho_lote_estatistico=lot},"return=minimal"),
            RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
                new {
                    tamanho_lote=lot,tamanho_amostra=plan.Sample,limite_aceitacao=plan.Ac,
                    limite_rejeicao=plan.Re,codigo_amostragem=plan.Code,
                    caixas_recebidas=totalBoxes>0?(decimal?)totalBoxes:null,
                    caixas_avaliar=totalInspect>0?(decimal?)totalInspect:null,
                    documento_gerado_em=(DateTimeOffset?)null
                },"return=minimal")
        );
        if(wasConcluded)
        {
            try
            {
                await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                    new {usuario_id=userId,entidade="inspecoes",entidade_id=id,
                        acao="retificacao_pos_conclusao",dados=new {tipo="quantidades",
                            antes=groupItems,depois=items,registrado_em=DateTimeOffset.UtcNow}},"return=minimal");
            }
            catch(Exception logError)
            {
                app.Logger.LogWarning(logError,"Audit log failed after changing completed inspection {InspectionId}",id);
            }
        }
        if(wasConcluded)
            await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
                $"id=eq.{Uri.EscapeDataString(id)}",
                new {revisao_obrigatoria=false,
                    documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        return Results.Ok(new {data=new {ok=true,plano=new {
            lote=lot,codigo=plan.Code,amostra=plan.Sample,ac=plan.Ac,re=plan.Re,
            caixasRecebidas=totalBoxes,caixasAvaliar=totalInspect,
        }},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar as quantidades da inspeção.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/dados", async (string id, EditInspectionDataRequest input, HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=grupo_inspecao_id,status,it_versao_id,parametros_amostragem&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var groupId=ins!.Value.GetProperty("grupo_inspecao_id").GetString()!;
        var wasConcluded=ins.Value.GetProperty("status").GetString()=="concluida";
        var originalIt=ins.Value.TryGetProperty("it_versao_id",out var oldIt)
            && oldIt.ValueKind==JsonValueKind.String?oldIt.GetString():null;
        var requestedIt=input.ItVersionId?.Trim();
        var itChanged=!string.IsNullOrWhiteSpace(requestedIt)
            && !string.Equals(originalIt,requestedIt,StringComparison.OrdinalIgnoreCase);
        if(input.DataInspecao.HasValue && input.ChegadaCd.HasValue && input.DataInspecao.Value<input.ChegadaCd.Value)
            return Results.Json(Error("A data da inspeção não pode ser anterior à chegada ao CD."),statusCode:400);
        if(ins.Value.GetProperty("status").GetString()=="cancelada")
            return Results.Json(Error("Esta inspeção está cancelada."),statusCode:409);
        // Validate before touching the parent FST or any saved item.
        if(InvalidOperationalUnits(input.Itens))
            return Results.Json(Error("Caixas e peças devem ser números inteiros e não negativos."),statusCode:400);
        var duplicateItems=(input.Itens??[]).Where(x=>!string.IsNullOrWhiteSpace(x.ProcessoItemId))
            .GroupBy(x=>x.ProcessoItemId,StringComparer.OrdinalIgnoreCase)
            .Any(g=>g.Count()>1);
        if(duplicateItems)
            return Results.Json(Error("Há um SKU duplicado na atualização. Atualize a inspeção."),statusCode:409);
        var previousItems=wasConcluded
            ? await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
                $"select=unidades_por_conjunto,processo_itens(*)&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}")
            : null;

        var groupRows=await RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
            $"select=processo_id,subprocesso_codigo&id=eq.{Uri.EscapeDataString(groupId)}&limit=1");
        var (group,gf)=FirstRow(groupRows);
        if(!gf) return Results.Json(Error("Grupo de inspeção não encontrado."),statusCode:404);
        var processId=group!.Value.GetProperty("processo_id").GetString()!;
        var isSubprocess=group.Value.TryGetProperty("subprocesso_codigo",out var sc)&&sc.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(sc.GetString());
        var parentRows=await RestAsync(client,token,HttpMethod.Get,"processos",
            $"select=it_versao_id&id=eq.{Uri.EscapeDataString(processId)}&limit=1");
        var (parent,hasParent)=FirstRow(parentRows);
        if(!hasParent)return Results.Json(Error("FST principal não encontrado."),statusCode:404);
        var parentIt=parent!.Value.TryGetProperty("it_versao_id",out var itProp)&&itProp.ValueKind==JsonValueKind.String?itProp.GetString():null;

        var processCode=(input.Codigo??"").Trim();
        var processUpdate=new Dictionary<string,object?> {
            ["cliente"]=string.IsNullOrWhiteSpace(input.Cliente)?null:input.Cliente.Trim(),
            ["nota_fiscal"]=string.IsNullOrWhiteSpace(input.NotaFiscal)?null:input.NotaFiscal.Trim(),
            ["origem"]=string.IsNullOrWhiteSpace(input.Origem)?null:input.Origem.Trim(),
            ["transporte"]=string.IsNullOrWhiteSpace(input.Transporte)?null:input.Transporte.Trim(),
            ["chegada_cd"]=input.ChegadaCd,
            ["atualizado_em"]=DateTimeOffset.UtcNow
        };
        if(!string.IsNullOrWhiteSpace(processCode)) processUpdate["codigo"]=processCode;
        // A troca de IT é efetivada APÓS o salvamento dos campos operacionais,
        // via função transacional: arquiva resultados anteriores e reutiliza fotos.
        // Nunca altere o id da IT antes de reiniciar os registros dependentes.
        if(!string.IsNullOrWhiteSpace(requestedIt)&&!Guid.TryParse(requestedIt,out _))
            return Results.Json(Error("Identificador da IT inválido."),statusCode:400);
        if(itChanged)
        {
            var version=await RestAsync(client,token,HttpMethod.Get,"it_versoes",
                $"select=id,status&id=eq.{Uri.EscapeDataString(requestedIt!)}&limit=1");
            var (chosen,valid)=FirstRow(version);
            if(!valid||chosen!.Value.GetProperty("status").GetString()!="publicada")
                return Results.Json(Error("Escolha uma versão publicada da IT."),statusCode:400);
        }
        if(isSubprocess)
        {
            // NF, chegada, origem e transporte pertencem exclusivamente ao
            // subprocesso. Só o cliente e a IT são compartilhados pelo FST.
            var updatedSubprocess=await RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",
                $"select=id,nota_fiscal,origem,transporte,chegada_cd&id=eq.{Uri.EscapeDataString(groupId)}",
                new{
                    nota_fiscal=string.IsNullOrWhiteSpace(input.NotaFiscal)?null:input.NotaFiscal.Trim(),
                    origem=string.IsNullOrWhiteSpace(input.Origem)?null:input.Origem.Trim(),
                    transporte=string.IsNullOrWhiteSpace(input.Transporte)?null:input.Transporte.Trim(),
                    chegada_cd=input.ChegadaCd
                },
                "return=representation");
            if(!FirstRow(updatedSubprocess).found)
                return Results.Json(Error("Não foi possível salvar a NF do subprocesso."),statusCode:409);
            var parentChanges=new {
                cliente=string.IsNullOrWhiteSpace(input.Cliente)?null:input.Cliente.Trim(),
                atualizado_em=DateTimeOffset.UtcNow
            };
            var updatedParent=await RestAsync(client,token,HttpMethod.Patch,"processos",
                $"select=id&id=eq.{Uri.EscapeDataString(processId)}",parentChanges,"return=representation");
            if(!FirstRow(updatedParent).found)
                return Results.Json(Error("Não foi possível salvar os dados compartilhados do FST."),statusCode:409);
        }
        else
        {
            var updatedParent=await RestAsync(client,token,HttpMethod.Patch,"processos",
                $"select=id&id=eq.{Uri.EscapeDataString(processId)}",processUpdate,"return=representation");
            if(!FirstRow(updatedParent).found)
                return Results.Json(Error("Não foi possível salvar o FST."),statusCode:409);
        }

        foreach(var item in input.Itens ?? [])
        {
            if(string.IsNullOrWhiteSpace(item.ProcessoItemId))
            {
                var hasData=!string.IsNullOrWhiteSpace(item.Sku)
                    || !string.IsNullOrWhiteSpace(item.Nome)
                    || !string.IsNullOrWhiteSpace(item.Lote)
                    || !string.IsNullOrWhiteSpace(item.Material)
                    || !string.IsNullOrWhiteSpace(item.Capacidade)
                    || item.Quantidade>0 || item.CaixasRecebidas>0
                    || item.CaixasInspecionadas>0 || (item.DistribuicaoCaixas?.Count??0)>0;
                if(!hasData) continue;
                var sku=string.IsNullOrWhiteSpace(item.Sku)
                    ? $"TMP-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}"
                    : item.Sku.Trim();
                var name=string.IsNullOrWhiteSpace(item.Nome)?"Produto em preenchimento":item.Nome.Trim();
                var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
                    $"select=id&sku=eq.{Uri.EscapeDataString(sku)}&limit=1");
                var (existingProduct,foundProduct)=FirstRow(productRows);
                string newProductId;
                if(foundProduct) newProductId=existingProduct!.Value.GetProperty("id").GetString()!;
                else
                {
                    var productNew=await RestAsync(client,token,HttpMethod.Post,"produtos","select=id",
                        new {sku,nome=name},"return=representation");
                    var (createdProduct,createdProductFound)=FirstRow(productNew);
                    if(!createdProductFound) throw new InvalidOperationException("Não foi possível criar o produto.");
                    newProductId=createdProduct!.Value.GetProperty("id").GetString()!;
                }
                var quantity=EffectiveReceived(item);
                var createdItem=await RestAsync(client,token,HttpMethod.Post,"processo_itens","select=id",
                    new {
                        processo_id=processId,produto_id=newProductId,
                        codigo_cliente=string.IsNullOrWhiteSpace(item.Sku)?null:item.Sku.Trim(),
                        quantidade_pv=item.QuantidadePv,
                        pv_numero=string.IsNullOrWhiteSpace(item.NumeroPedidoPv)?null:item.NumeroPedidoPv.Trim(),
                        pv_fst=string.IsNullOrWhiteSpace(item.FstPv)?null:item.FstPv.Trim(),
                        lote=string.IsNullOrWhiteSpace(item.Lote)?null:item.Lote.Trim(),
                        material=string.IsNullOrWhiteSpace(item.Material)?null:item.Material.Trim(),
                        capacidade=string.IsNullOrWhiteSpace(item.Capacidade)?null:item.Capacidade.Trim(),
                        quantidade=quantity,
                        quantidade_por_caixa=OperationalUnitsPerBox(item),
                        caixas_recebidas=OperationalBoxesReceived(item)>0?(decimal?)OperationalBoxesReceived(item):null,
                        caixas_inspecionadas=OperationalBoxesToEvaluate(item)>0?(decimal?)OperationalBoxesToEvaluate(item):null,
                        distribuicao_caixas=NormalizeComponentDistribution(item)
                    },"return=representation");
                var (newItem,itemFound)=FirstRow(createdItem);
                if(!itemFound) throw new InvalidOperationException("Não foi possível adicionar o item à inspeção.");
                item.ProcessoItemId=newItem!.Value.GetProperty("id").GetString()!;
                await RestAsync(client,token,HttpMethod.Post,"grupo_inspecao_itens","",
                    new {grupo_inspecao_id=groupId,processo_item_id=item.ProcessoItemId,
                        quantidade_componente=quantity,
                        unidades_por_conjunto=item.UnidadesPorConjunto<=0?1m:item.UnidadesPorConjunto},"return=minimal");
                // Novo produto já foi cadastrado e vinculado; evitar quatro requisições redundantes.
                continue;
            }
            var effectiveQuantity=EffectiveReceived(item);
            var productId=(string?)null;
            if(!string.IsNullOrWhiteSpace(item.Sku))
            {
                var sku=item.Sku.Trim();
                var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
                    $"select=id&sku=ilike.{Uri.EscapeDataString(sku)}&limit=1");
                var (prod,pf)=FirstRow(productRows);
                if(pf) productId=prod!.Value.GetProperty("id").GetString();
                else
                {
                    var created=await RestAsync(client,token,HttpMethod.Post,"produtos","select=id",
                        new {sku,nome=string.IsNullOrWhiteSpace(item.Nome)?"Produto em preenchimento":item.Nome.Trim()},"return=representation");
                    var (pr,pc)=FirstRow(created);
                    if(pc) productId=pr!.Value.GetProperty("id").GetString();
                }
                if(!string.IsNullOrWhiteSpace(productId) && !string.IsNullOrWhiteSpace(item.Nome))
                    await RestAsync(client,token,HttpMethod.Patch,"produtos",$"id=eq.{Uri.EscapeDataString(productId)}",
                        new {nome=item.Nome.Trim()},"return=minimal");
            }

            var patch=new Dictionary<string,object?> {
                ["lote"]=string.IsNullOrWhiteSpace(item.Lote)?null:item.Lote.Trim(),
                ["codigo_cliente"]=string.IsNullOrWhiteSpace(item.Sku)?null:item.Sku.Trim(),
                ["quantidade_pv"]=item.QuantidadePv,
                ["pv_numero"]=string.IsNullOrWhiteSpace(item.NumeroPedidoPv)?null:item.NumeroPedidoPv.Trim(),
                ["pv_fst"]=string.IsNullOrWhiteSpace(item.FstPv)?null:item.FstPv.Trim(),
                ["material"]=string.IsNullOrWhiteSpace(item.Material)?null:item.Material.Trim(),
                ["capacidade"]=string.IsNullOrWhiteSpace(item.Capacidade)?null:item.Capacidade.Trim(),
                ["quantidade"]=effectiveQuantity,
                ["quantidade_por_caixa"]=OperationalUnitsPerBox(item),
                ["caixas_recebidas"]=OperationalBoxesReceived(item)>0?(decimal?)OperationalBoxesReceived(item):null,
                ["caixas_inspecionadas"]=OperationalBoxesToEvaluate(item)>0?(decimal?)OperationalBoxesToEvaluate(item):null,
                ["distribuicao_caixas"]=NormalizeComponentDistribution(item)
            };
            if(!string.IsNullOrWhiteSpace(productId)) patch["produto_id"]=productId;
            await RestAsync(client,token,HttpMethod.Patch,"processo_itens",$"id=eq.{Uri.EscapeDataString(item.ProcessoItemId)}",patch,"return=minimal");
            await RestAsync(client,token,HttpMethod.Patch,"grupo_inspecao_itens",
                $"grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}&processo_item_id=eq.{Uri.EscapeDataString(item.ProcessoItemId)}",
                new {unidades_por_conjunto=item.UnidadesPorConjunto<=0?1m:item.UnidadesPorConjunto,quantidade_componente=effectiveQuantity},"return=minimal");
        }

        if(!await OperationalQuantitiesPersisted(client,token,groupId,input.Itens??[]))
            return Results.Json(Error("A quantidade gravada diverge do valor informado. Atualize a inspeção e confira os valores antes de tentar novamente."),statusCode:409);
        var links=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",
            $"select=unidades_por_conjunto,processo_itens(id,quantidade,caixas_recebidas,caixas_inspecionadas)&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
        var lots=new List<long>();
        decimal totalBoxes=0,totalInspect=0;
        if(links is {ValueKind:JsonValueKind.Array})
        {
            foreach(var link in links.Value.EnumerateArray())
            {
                var per=link.TryGetProperty("unidades_por_conjunto",out var up)&&up.ValueKind==JsonValueKind.Number?up.GetDecimal():1m;
                if(per<=0) per=1m;
                if(!link.TryGetProperty("processo_itens",out var pi)||pi.ValueKind!=JsonValueKind.Object) continue;
                var qty=pi.TryGetProperty("quantidade",out var q)&&q.ValueKind==JsonValueKind.Number?q.GetDecimal():0m;
                if(qty>0) lots.Add((long)Math.Floor(qty/per));
                if(pi.TryGetProperty("caixas_recebidas",out var cr)&&cr.ValueKind==JsonValueKind.Number) totalBoxes+=cr.GetDecimal();
                if(pi.TryGetProperty("caixas_inspecionadas",out var ci)&&ci.ValueKind==JsonValueKind.Number) totalInspect+=ci.GetDecimal();
            }
        }
        var lot=lots.Count>0?lots.Min():1;
        var level=string.IsNullOrWhiteSpace(input.InspectionLevel)?"I":input.InspectionLevel;
        var plan=SamplingPlan(lot,level);

        await RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",$"id=eq.{Uri.EscapeDataString(groupId)}",
            new {tamanho_lote_estatistico=lot},"return=minimal");
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {
                tamanho_lote=lot,tamanho_amostra=plan.Sample,limite_aceitacao=plan.Ac,limite_rejeicao=plan.Re,
                nivel_inspecao=level,codigo_amostragem=plan.Code,
                caixas_recebidas=totalBoxes>0?(decimal?)totalBoxes:null,
                caixas_avaliar=totalInspect>0?(decimal?)totalInspect:null,
                data_inspecao=input.DataInspecao,
                observacao_interna=string.IsNullOrWhiteSpace(input.ObservacaoInterna)?null:input.ObservacaoInterna.Trim(),
                documento_gerado_em=(DateTimeOffset?)null
            },"return=minimal");

        JsonElement? restart=null;
        if(itChanged)
        {
            restart=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_reiniciar_inspecao_it","",
                new{p_inspecao_id=id,p_it_versao_id=requestedIt!});
            if(restart is not {ValueKind:JsonValueKind.Object}
                || !restart.Value.TryGetProperty("ok",out var ok)
                || !ok.GetBoolean())
                throw new InvalidOperationException("O reinício da inspeção não foi confirmado pelo banco.");
            // A IT principal é apenas a referência padrão para novas entradas.
            if(string.IsNullOrWhiteSpace(parentIt))
                await RestAsync(client,token,HttpMethod.Patch,"processos",
                    $"id=eq.{Uri.EscapeDataString(processId)}",
                    new {it_versao_id=requestedIt}, "return=minimal");
        }
        if(wasConcluded&&!itChanged)
        {
            try
            {
                await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                    new {usuario_id=userId,entidade="inspecoes",entidade_id=id,
                        acao="retificacao_pos_conclusao",dados=new {tipo="dados",
                            antes=new {inspecao=insRows,itens=previousItems},
                            depois=input,registrado_em=DateTimeOffset.UtcNow}},"return=minimal");
            }
            catch(Exception logError)
            {
                app.Logger.LogWarning(logError,"Audit log failed after changing completed inspection {InspectionId}",id);
            }
        }
        if(wasConcluded&&!itChanged)
            await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
                $"id=eq.{Uri.EscapeDataString(id)}",
                new {revisao_obrigatoria=false,
                    documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        return Results.Ok(new {data=new {ok=true,reiniciada=itChanged,fotosPreservadas=restart?.GetProperty("fotosPreservadas").GetInt32()??0,plano=new {lote=lot,codigo=plan.Code,amostra=plan.Sample,ac=plan.Ac,re=plan.Re,caixasRecebidas=totalBoxes,caixasAvaliar=totalInspect}},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao atualizar dados da inspeção.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/iniciar", async (string id,HttpRequest request,IHttpClientFactory factory) =>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var result=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=status,it_versao_id,grupo_inspecao_id,parametros_amostragem&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (row,found)=FirstRow(result);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(row!.Value.GetProperty("status").GetString()!="aberta")
            return Results.Json(Error("Inspeção já iniciada ou encerrada."),statusCode:409);
        var it=row.Value.GetProperty("it_versao_id");
        if(it.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(it.GetString()))
            return Results.Json(Error("Selecione e salve uma IT antes de iniciar."),statusCode:400);
        var groupId=row.Value.GetProperty("grupo_inspecao_id").GetString()!;
        var started=await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}&status=eq.aberta",
            new {status="em_andamento",iniciada_em=DateTimeOffset.UtcNow},"return=representation");
        if(started is not {ValueKind:JsonValueKind.Array} || started.Value.GetArrayLength()==0)
            return Results.Json(Error("Esta inspeção já foi iniciada por outra sessão. Atualize o painel."),statusCode:409);
        await RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",$"id=eq.{Uri.EscapeDataString(groupId)}",
            new {status="em_inspecao"},"return=minimal");
        return Results.Ok(new {data=new {ok=true,status="em_andamento"},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao iniciar inspeção.",e.Message),statusCode:500);}
});

// Kanban reversal is intentionally limited to started inspections, never completed ones.
// Keep collected evidence and checklist data intact: only the operational status changes.
app.MapPost("/api/inspecoes/{id}/voltar-nao-iniciada", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inspeção inválida."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,authorized)=FirstRow(profileRows);
        if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para mover a inspeção."),statusCode:403);
        var rows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupo_inspecao_id&excluido_em=is.null&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inspection,found)=FirstRow(rows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(inspection!.Value.GetProperty("status").GetString()!="em_andamento")
            return Results.Json(Error("Somente inspeções em andamento podem voltar a Não iniciadas."),statusCode:409);
        var groupId=inspection.Value.TryGetProperty("grupo_inspecao_id",out var groupVal)&&groupVal.ValueKind==JsonValueKind.String
            ?groupVal.GetString():null;
        if(string.IsNullOrWhiteSpace(groupId))
            return Results.Json(Error("Inspeção sem grupo de trabalho."),statusCode:409);

        // Compare-and-swap guards against another operator concluding the inspection meanwhile.
        var updated=await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}&status=eq.em_andamento&excluido_em=is.null",
            new {status="aberta",iniciada_em=(DateTimeOffset?)null},"return=representation");
        if(updated is not {ValueKind:JsonValueKind.Array}||updated.Value.GetArrayLength()==0)
            return Results.Json(Error("O status mudou em outra sessão. Atualize o Kanban."),statusCode:409);

        // Other inspections may share the group. Only reset the group when none
        // is in progress or complete. Never touch observations, measurements, or photos.
        var siblings=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}&id=neq.{Uri.EscapeDataString(id)}&status=in.(em_andamento,concluida)&excluido_em=is.null&limit=1");
        if(siblings is {ValueKind:JsonValueKind.Array} && siblings.Value.GetArrayLength()==0)
            await RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",
                $"id=eq.{Uri.EscapeDataString(groupId)}",
                new {status="planejado"},"return=minimal");
        return Results.Ok(new{data=new{ok=true,status="aberta"},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível mover a inspeção.",e.Message),statusCode:500);}
});

app.MapGet("/api/amostragem/plano", (long lote, string? nivel) =>
{
    var plan = SamplingPlan(lote, string.IsNullOrWhiteSpace(nivel) ? "I" : nivel);
    return Results.Ok(new { data = new { codigo = plan.Code, amostra = plan.Sample, ac = plan.Ac, re = plan.Re, lote }, error = (object?)null });
});

app.MapPost("/api/inspecoes/{id}/unidades", async (string id, RegisterUnitRequest input, HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);

        var existing=await RestAsync(client,token,HttpMethod.Get,"inspecao_registros",
            $"select=id,conforme&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=sequencia.asc");
        var rows=existing is { ValueKind:JsonValueKind.Array } ? existing.Value.EnumerateArray().ToList() : [];
        var seq=rows.Count+1;

        var created=await RestAsync(client,token,HttpMethod.Post,"inspecao_registros","select=id",
            new { inspecao_id=id, sequencia=seq, conforme=input.Conforme },"return=representation");
        var (regRow,found)=FirstRow(created);
        if(!found) throw new InvalidOperationException("Falha ao registrar unidade.");
        var regId=regRow!.Value.GetProperty("id").GetString()!;

        if(!input.Conforme && !string.IsNullOrWhiteSpace(input.ChecklistId) && !string.IsNullOrWhiteSpace(input.Descricao))
        {
            var checklistSeverity=string.IsNullOrWhiteSpace(input.Severidade)?"grave":input.Severidade;
            var ncSeverity=checklistSeverity switch
            {
                "critico" => "critica",
                "toleravel" => "leve",
                _ => "maior"
            };

            await RestAsync(client,token,HttpMethod.Post,"inspecao_nao_conformidades","",
                new {
                    inspecao_id=id,
                    inspecao_registro_id=regId,
                    processo_item_id=string.IsNullOrWhiteSpace(input.ItemId)?null:input.ItemId,
                    checklist_id=input.ChecklistId,
                    descricao=input.Descricao!.Trim(),
                    severidade=ncSeverity,
                    tipo="amostragem"
                },"return=minimal");

            await RestAsync(client,token,HttpMethod.Post,"inspecao_checklist_resultados",
                "on_conflict=inspecao_id,checklist_id",
                new {
                    inspecao_id=id,
                    checklist_id=input.ChecklistId,
                    resultado="nao_conforme",
                    severidade_confirmada=checklistSeverity,
                    registrado_por=userId,
                    registrado_em=DateTimeOffset.UtcNow
                },"resolution=merge-duplicates,return=minimal");
        }

        var all=await RestAsync(client,token,HttpMethod.Get,"inspecao_registros",
            $"select=conforme&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var allRows=all is { ValueKind:JsonValueKind.Array } ? all.Value.EnumerateArray().ToList() : [];
        var total=allRows.Count;
        var nc=allRows.Count(x=>x.TryGetProperty("conforme",out var conf) && conf.ValueKind==JsonValueKind.False);
        var ok=total-nc;

        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new { total_inspecionado=total,total_conforme=ok,total_nao_conforme=nc },"return=minimal");

        var ins=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=limite_rejeicao&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        int? re=null;
        var (ir,ifound)=FirstRow(ins);
        if(ifound && ir!.Value.TryGetProperty("limite_rejeicao",out var reEl) && reEl.ValueKind==JsonValueKind.Number && reEl.TryGetInt32(out var rv)) re=rv;

        return Results.Ok(new { data=new { sequencia=seq,total,total_conforme=ok,total_nao_conforme=nc,limite_rejeicao=re,re_atingido=re.HasValue&&nc>=re.Value }, error=(object?)null });
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao registrar unidade.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/checklist/{checkId}", async (string id,string checkId,ChecklistResultRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actingUser)=await InspectionEditContext(client,token,id);
        var previous=completed?await RestAsync(client,token,HttpMethod.Get,"inspecao_checklist_resultados",
            $"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&checklist_id=eq.{Uri.EscapeDataString(checkId)}&limit=1"):null;
        var userId=actingUser;

        var checkTask=RestAsync(client,token,HttpMethod.Get,"it_checklist",
            $"select=classificacao_sugerida,grupo,it_versao_id&id=eq.{Uri.EscapeDataString(checkId)}&limit=1");
        var inspectionTask=RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=tamanho_amostra,total_inspecionado,total_nao_conforme,nivel_inspecao,limite_rejeicao,it_versao_id&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        await Task.WhenAll(checkTask,inspectionTask);
        var (check,checkFound)=FirstRow(checkTask.Result);
        if(!checkFound) return Results.Json(Error("Verificação não encontrada."),statusCode:404);

        var automaticSeverity=check!.Value.TryGetProperty("classificacao_sugerida",out var cs) && cs.ValueKind==JsonValueKind.String
            ? cs.GetString() : null;
        var group=check.Value.TryGetProperty("grupo",out var gp)&&gp.ValueKind==JsonValueKind.String?gp.GetString()??"": "";
        var dimensionalSummary=string.Equals(group.Trim(),"Dimensional",StringComparison.OrdinalIgnoreCase);

        var (inspection,inspectionFound)=FirstRow(inspectionTask.Result);
        if(!inspectionFound) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var itVersionId=inspection!.Value.TryGetProperty("it_versao_id",out var iv)&&iv.ValueKind==JsonValueKind.String?iv.GetString():null;
        if(string.IsNullOrWhiteSpace(itVersionId)||!check.Value.TryGetProperty("it_versao_id",out var cv)||cv.GetString()!=itVersionId)
            return Results.Json(Error("A verificação não pertence à IT desta inspeção."),statusCode:409);
        var sample=inspection!.Value.TryGetProperty("tamanho_amostra",out var sm)&&sm.ValueKind==JsonValueKind.Number?sm.GetInt32():0;
        var currentUniqueNc=inspection.Value.TryGetProperty("total_nao_conforme",out var unc)&&unc.ValueKind==JsonValueKind.Number?unc.GetInt32():0;
        var priorInspected=inspection.Value.TryGetProperty("total_inspecionado",out var insCount)&&insCount.ValueKind==JsonValueKind.Number?insCount.GetInt32():0;
        var currentLevel=inspection.Value.TryGetProperty("nivel_inspecao",out var lvl)&&lvl.ValueKind==JsonValueKind.String?lvl.GetString():"I";
        var rejectLimit=inspection.Value.TryGetProperty("limite_rejeicao",out var reject)&&reject.ValueKind==JsonValueKind.Number?reject.GetInt32():int.MaxValue;

        var result=(input.Resultado??"").Trim();
        if(result is not ("conforme" or "nao_conforme" or "nao_aplicavel"))
            return Results.Json(Error("Resultado de verificação inválido."),statusCode:400);

        var scopeQty=dimensionalSummary?10:sample;
        var evaluated=result=="nao_aplicavel"?0:scopeQty;
        var ncQty=result=="nao_conforme"?Math.Max(input.QuantidadeNc??1,1):0;
        if(scopeQty>0 && ncQty>scopeQty)
            return Results.Json(Error($"A quantidade NC não pode ultrapassar {scopeQty} nesta verificação."),statusCode:400);

        await RestAsync(client,token,HttpMethod.Post,"inspecao_checklist_resultados",
            "on_conflict=inspecao_id,checklist_id",
            new {
                inspecao_id=id,
                checklist_id=checkId,
                resultado=result,
                quantidade_avaliada=evaluated,
                quantidade_nc=ncQty,
                severidade_confirmada=result=="nao_conforme"?automaticSeverity:null,
                registrado_por=userId,
                registrado_em=DateTimeOffset.UtcNow
            },"resolution=merge-duplicates,return=minimal");

        // A cobertura da amostra é controlada pelas verificações não dimensionais.
        // Dimensionais têm escopo próprio e fixo de 10 medições por parâmetro.
        var activeChecksTask=RestAsync(client,token,HttpMethod.Get,"it_checklist",
            $"select=id,grupo&it_versao_id=eq.{Uri.EscapeDataString(itVersionId!)}&ativo=eq.true");
        var allResultsTask=RestAsync(client,token,HttpMethod.Get,"inspecao_checklist_resultados",
            $"select=checklist_id,resultado,quantidade_avaliada,quantidade_nc&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        await Task.WhenAll(activeChecksTask,allResultsTask);
        var activeChecks=activeChecksTask.Result;
        var allResults=allResultsTask.Result;
        var resultById=new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
        if(allResults is {ValueKind:JsonValueKind.Array})
            foreach(var row in allResults.Value.EnumerateArray())
                if(row.TryGetProperty("checklist_id",out var ci)&&ci.ValueKind==JsonValueKind.String&&ci.GetString() is string cid)
                    resultById[cid]=row;

        var fullSampleChecks=new List<string>();
        if(activeChecks is {ValueKind:JsonValueKind.Array})
            foreach(var row in activeChecks.Value.EnumerateArray())
            {
                var idEl=row.GetProperty("id").GetString();
                var g=row.TryGetProperty("grupo",out var ge)&&ge.ValueKind==JsonValueKind.String?ge.GetString()??"":"";
                if(!string.Equals(g.Trim(),"Dimensional",StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(idEl))
                    fullSampleChecks.Add(idEl!);
            }

        var complete=fullSampleChecks.Count>0 && fullSampleChecks.All(cid=>
        {
            if(!resultById.TryGetValue(cid,out var rr)) return false;
            var rv=rr.TryGetProperty("resultado",out var re)&&re.ValueKind==JsonValueKind.String?re.GetString():"";
            if(rv=="nao_aplicavel") return true;
            var q=rr.TryGetProperty("quantidade_avaliada",out var qa)&&qa.ValueKind==JsonValueKind.Number?qa.GetInt32():0;
            return (rv=="conforme"||rv=="nao_conforme") && q>=sample;
        });

        var ncRows=resultById
            .Where(kv=>fullSampleChecks.Contains(kv.Key,StringComparer.OrdinalIgnoreCase))
            .Select(kv=>kv.Value)
            .Where(rr=>rr.TryGetProperty("resultado",out var rs)&&rs.ValueKind==JsonValueKind.String&&rs.GetString()=="nao_conforme")
            .Select(rr=>rr.TryGetProperty("quantidade_nc",out var qn)&&qn.ValueKind==JsonValueKind.Number?qn.GetInt32():0)
            .Where(x=>x>0)
            .ToList();

        var reconciliation=ncRows.Count>1;
        var uniqueNc=ncRows.Count switch
        {
            0 => 0,
            1 => ncRows[0],
            _ => Math.Max(currentUniqueNc,ncRows.Max())
        };
        var inspected=complete?sample:Math.Min(Math.Max(priorInspected,0),sample);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {
                total_inspecionado=inspected,
                total_nao_conforme=uniqueNc,
                total_conforme=Math.Max(inspected-uniqueNc,0)
            },"return=minimal");

        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actingUser,
                "retificacao_verificacao",
                new {checklist_id=checkId,anterior=FirstRow(previous).row?.GetRawText()},
                new {checklist_id=checkId,resultado=result,quantidade_nc=ncQty,
                    amostra_coberta=inspected,nc_unicas=uniqueNc});
        return Results.Ok(new { data=new {
            ok=true,resultado=result,severidade=automaticSeverity,
            quantidade_avaliada=evaluated,quantidade_nc=ncQty,
            amostra_completa=complete,total_inspecionado=inspected,total_nao_conforme=uniqueNc,
            reconciliacao_nc_necessaria=reconciliation,
            re_atingido=uniqueNc>=rejectLimit,nivel_inspecao=currentLevel,limite_rejeicao=rejectLimit
        },error=(object?)null });
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar checklist.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/ampliar-nivel",async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actingUser)=await InspectionEditContext(client,token,id);
        if(completed)return Results.Json(Error("A ampliação só é permitida durante a inspeção em andamento."),statusCode:409);
        var oldRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=status,nivel_inspecao,tamanho_lote,tamanho_amostra,codigo_amostragem,limite_aceitacao,limite_rejeicao,total_inspecionado,total_nao_conforme&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inspection,found)=FirstRow(oldRows);
        if(!found)return Results.Json(Error("Inspeção não localizada."),statusCode:404);
        var prior=inspection!.Value;
        var status=prior.GetProperty("status").GetString();
        var level=prior.GetProperty("nivel_inspecao").GetString();
        if(status!="em_andamento"||level!="I")
            return Results.Json(Error("A ampliação automática está disponível apenas para o nível I em andamento."),statusCode:409);
        var nc=prior.GetProperty("total_nao_conforme").GetInt32();
        var re=prior.GetProperty("limite_rejeicao").GetInt32();
        if(nc<re)
            return Results.Json(Error("A quantidade de NC ainda não atingiu o limite de rejeição do nível I."),statusCode:409);
        var lot=prior.GetProperty("tamanho_lote").GetInt64();
        var currentSample=prior.GetProperty("tamanho_amostra").GetInt32();
        var plan=SamplingPlan(lot,"II");
        if(plan.Sample<=currentSample)
            return Results.Json(Error("O nível II não amplia a amostragem para este lote."),statusCode:409);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}&nivel_inspecao=eq.I&status=eq.em_andamento",
            new {nivel_inspecao="II",codigo_amostragem=plan.Code,tamanho_amostra=plan.Sample,
                limite_aceitacao=plan.Ac,limite_rejeicao=plan.Re,
                documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        await RestAsync(client,token,HttpMethod.Post,"audit_log","",
            new {usuario_id=actingUser,entidade="inspecoes",entidade_id=id,acao="ampliacao_amostragem_nivel_ii",
                dados=new {antes=prior.GetRawText(),depois=new{
                    nivel_inspecao="II",codigo_amostragem=plan.Code,tamanho_amostra=plan.Sample,
                    limite_aceitacao=plan.Ac,limite_rejeicao=plan.Re,
                    novas_amostras=Math.Max(plan.Sample-currentSample,0),nc_preservadas=nc
                }}}, "return=minimal");
        return Results.Ok(new{data=new{nivel_inspecao="II",codigo_amostragem=plan.Code,
            tamanho_amostra=plan.Sample,limite_aceitacao=plan.Ac,limite_rejeicao=plan.Re,
            amostras_adicionais=plan.Sample-currentSample,total_nao_conforme=nc},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:403);}
    catch(Exception e){return Results.Json(Error("Falha ao ampliar amostragem.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/amostragem/resumo", async (string id,SampleSummaryRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actor)=await InspectionEditContext(client,token,id);
        var rows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=tamanho_amostra,total_inspecionado,total_nao_conforme&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inspection,found)=FirstRow(rows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var sample=inspection!.Value.TryGetProperty("tamanho_amostra",out var sm)&&sm.ValueKind==JsonValueKind.Number?sm.GetInt32():0;
        var inspected=inspection.Value.TryGetProperty("total_inspecionado",out var ti)&&ti.ValueKind==JsonValueKind.Number?ti.GetInt32():0;
        if(input.TotalNaoConforme<0 || (sample>0 && input.TotalNaoConforme>sample))
            return Results.Json(Error($"NC únicas deve ficar entre 0 e {sample}."),statusCode:400);

        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {
                total_nao_conforme=input.TotalNaoConforme,
                total_conforme=Math.Max(inspected-input.TotalNaoConforme,0)
            },"return=minimal");
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actor,
                "retificacao_amostragem",
                new {nc_anterior=inspection.Value.TryGetProperty("total_nao_conforme",out var prev)?prev.ToString():null},
                new {nc_unicas=input.TotalNaoConforme,total_conforme=Math.Max(inspected-input.TotalNaoConforme,0)});
        return Results.Ok(new {data=new {total_nao_conforme=input.TotalNaoConforme,total_conforme=Math.Max(inspected-input.TotalNaoConforme,0)},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao atualizar resumo da amostragem.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/observacao-interna", async (string id,InternalNoteRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actor)=await InspectionEditContext(client,token,id);
        var previous=completed?await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=observacao_interna&id=eq.{Uri.EscapeDataString(id)}&limit=1"):null;
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}",new { observacao_interna=string.IsNullOrWhiteSpace(input.Texto)?null:input.Texto.Trim() },"return=minimal");
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actor,
                "retificacao_observacao_interna",
                new {anterior=FirstRow(previous).row?.GetRawText()},
                new {texto=input.Texto});
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar observação interna.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/dimensionais/{itemId}/{paramId}/config", async (string id,string itemId,string paramId,DimConfigRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actingUser)=await InspectionEditContext(client,token,id);
        var previousRows=await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensional_configuracoes",
            $"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(itemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}&limit=1");
        var (previous,hasPrevious)=FirstRow(previousRows);
        decimal? min=null,max=null;
        var deviation=input.Desvio ?? input.DesvioMais ?? input.DesvioMenos;
        if(deviation<0)return Results.Json(Error("O desvio dimensional não pode ser negativo."),statusCode:400);
        if(input.ValorNominal.HasValue && deviation.HasValue)
        {
            min=input.ValorNominal.Value-deviation.Value;
            max=input.ValorNominal.Value+deviation.Value;
        }
        var unit=string.IsNullOrWhiteSpace(input.Unidade)?null:input.Unidade.Trim();
        var autoSpec=input.ValorNominal.HasValue && deviation.HasValue
            ? $"{input.ValorNominal.Value:0.###}{(string.IsNullOrWhiteSpace(unit)?"":" "+unit)} ± {deviation.Value:0.###}{(string.IsNullOrWhiteSpace(unit)?"":" "+unit)}"
            : null;

        var saved=await RestAsync(client,token,HttpMethod.Post,"inspecao_dimensional_configuracoes",
            "on_conflict=inspecao_id,processo_item_id,parametro_id&select=*",
            new {
                inspecao_id=id,
                processo_item_id=itemId,
                parametro_id=paramId,
                nao_aplicavel=input.NaoAplicavel,
                equipamento=input.Equipamento,
                codigo_equipamento=input.CodigoEquipamento,
                unidade=unit,
                valor_nominal=input.ValorNominal,
                desvio_menos=deviation,
                desvio_mais=deviation,
                minimo_aceitavel=min,
                maximo_aceitavel=max,
                especificacao_desvio=autoSpec,
                tipo_referencia=input.TipoReferencia,
                referencia_outro=input.TipoReferencia=="outro"?input.ReferenciaOutro:null,
                atualizado_em=DateTimeOffset.UtcNow
            },"resolution=merge-duplicates,return=representation");
        var (row,found)=FirstRow(saved);
        var updatedMeasurements=new List<object>();
        var currentMeasurements=await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensionais",
            $"select=id,valor,conforme&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(itemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}");
        if(currentMeasurements is {ValueKind:JsonValueKind.Array})
        {
            foreach(var measured in currentMeasurements.Value.EnumerateArray())
            {
                if(!measured.TryGetProperty("valor",out var measuredValue) || measuredValue.ValueKind!=JsonValueKind.Number)
                    continue;
                var value=measuredValue.GetDecimal();
                bool? expected=input.NaoAplicavel || (min is null && max is null) ? null
                    : (min is null || value>=min.Value) && (max is null || value<=max.Value);
                bool? actual=measured.TryGetProperty("conforme",out var conf)
                    ? conf.ValueKind==JsonValueKind.True ? true : conf.ValueKind==JsonValueKind.False ? false : null
                    : null;
                if(expected==actual)continue;
                var measurementId=measured.GetProperty("id").GetString()!;
                await RestAsync(client,token,HttpMethod.Patch,"inspecao_dimensionais",
                    $"id=eq.{Uri.EscapeDataString(measurementId)}",
                    new {conforme=expected},"return=minimal");
                updatedMeasurements.Add(new {id=measurementId,conforme=expected});
            }
        }
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actingUser,
                "retificacao_criterio_dimensional",
                new {processo_item_id=itemId,parametro_id=paramId,configuracao_anterior=hasPrevious?previous!.Value.GetRawText():null},
                new {processo_item_id=itemId,parametro_id=paramId,configuracao_nova=found?row!.Value.GetRawText():null,medicoes_recalculadas=updatedMeasurements.Count});
        return Results.Ok(new {data=found?row:(object?)null,
            medicoesAtualizadas=updatedMeasurements,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar configuração dimensional.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/dimensionais/{itemId}/{paramId}/{seq:int}", async (string id,string itemId,string paramId,int seq,DimValueRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        if(seq<1 || seq>10) return Results.Json(Error("As análises dimensionais usam exatamente 10 medições por parâmetro."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actingUser)=await InspectionEditContext(client,token,id);
        var prior=completed
            ? await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensionais",
                $"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(itemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}&sequencia_amostra=eq.{seq}&limit=1")
            : null;
        var cfgRows=await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensional_configuracoes",
            $"select=nao_aplicavel,unidade,minimo_aceitavel,maximo_aceitavel&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(itemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}&limit=1");
        var (cfg,found)=FirstRow(cfgRows);
        if(found && cfg!.Value.TryGetProperty("nao_aplicavel",out var na) && na.ValueKind==JsonValueKind.True)
            return Results.Json(Error("Este parâmetro está marcado como não aplicável."),statusCode:409);

        decimal? min=null,max=null;
        string? unit=input.Unidade;
        if(found)
        {
            if(cfg!.Value.TryGetProperty("minimo_aceitavel",out var mn)&&mn.ValueKind==JsonValueKind.Number) min=mn.GetDecimal();
            if(cfg.Value.TryGetProperty("maximo_aceitavel",out var mx)&&mx.ValueKind==JsonValueKind.Number) max=mx.GetDecimal();
            if(string.IsNullOrWhiteSpace(unit)&&cfg.Value.TryGetProperty("unidade",out var un)&&un.ValueKind==JsonValueKind.String) unit=un.GetString();
        }
        bool? conforme=min is null&&max is null?null:(min is null||input.Valor>=min)&&(max is null||input.Valor<=max);

        var saved=await RestAsync(client,token,HttpMethod.Post,"inspecao_dimensionais",
            "on_conflict=inspecao_id,processo_item_id,parametro_id,sequencia_amostra&select=*",
            new {
                inspecao_id=id,
                processo_item_id=itemId,
                parametro_id=paramId,
                sequencia_amostra=seq,
                valor=input.Valor,
                unidade=unit,
                conforme
            },"resolution=merge-duplicates,return=representation");
        var (row,ok)=FirstRow(saved);
        if(completed && ok)
            await AuditCompletedInspectionEdit(client,token,id,actingUser,
                "retificacao_medicao_dimensional",
                new {processo_item_id=itemId,parametro_id=paramId,sequencia=seq,anterior=FirstRow(prior).row?.GetRawText()},
                new {processo_item_id=itemId,parametro_id=paramId,sequencia=seq,atual=row!.Value.GetRawText()});
        return Results.Ok(new {data=ok?row:(object?)null,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar medição.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/dimensionais/finalizar", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actor)=await InspectionEditContext(client,token,id);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {dimensionais_finalizados=true},"return=minimal");
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actor,
                "revalidacao_dimensionais",null,new {dimensionais_finalizados=true},needsReview:false);
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(Exception e){return Results.Json(Error("Falha ao finalizar dimensionais.",e.Message),statusCode:500);}
});

app.MapPut("/api/inspecoes/{id}/testes/{testId}", async (string id,string testId,TestResultRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,userId)=await InspectionEditContext(client,token,id);
        var previous=completed?await RestAsync(client,token,HttpMethod.Get,"inspecao_testes_resultados",
            $"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&teste_id=eq.{Uri.EscapeDataString(testId)}&limit=1"):null;
        await RestAsync(client,token,HttpMethod.Post,"inspecao_testes_resultados",
            "on_conflict=inspecao_id,teste_id",
            new {inspecao_id=id,teste_id=testId,resultado=input.Resultado,registrado_por=userId,registrado_em=DateTimeOffset.UtcNow},
            "resolution=merge-duplicates,return=minimal");

        // Registrar o resultado não conclui automaticamente a etapa; o inspetor decide.
        // Se uma medição for alterada depois da conclusão, exige nova confirmação.
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {testes_finalizados=false},"return=minimal");
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,userId,
                "retificacao_teste_especial",
                new {teste_id=testId,anterior=FirstRow(previous).row?.GetRawText()},
                new {teste_id=testId,resultado=input.Resultado});
        return Results.Ok(new {data=new {ok=true,finalizados=false},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar teste.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/testes/finalizar", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var (completed,actor)=await InspectionEditContext(client,token,id);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {testes_finalizados=true},"return=minimal");
        if(completed)
            await AuditCompletedInspectionEdit(client,token,id,actor,
                "revalidacao_testes_especiais",new {testes_finalizados=false},
                new {testes_finalizados=true},needsReview:false);
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(Exception e){return Results.Json(Error("Falha ao finalizar testes.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/concluir", async (string id,FinishInspectionRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=status,resultado,observacoes,concluida_em,grupo_inspecao_id,it_versao_id,tamanho_amostra,total_inspecionado,total_nao_conforme,limite_rejeicao,dimensionais_finalizados,testes_finalizados&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var i=ins!.Value;
        var status=i.GetProperty("status").GetString();
        if(status is not ("em_andamento" or "concluida"))
            return Results.Json(Error("Inicie a inspeção antes de concluir."),statusCode:409);
        var concluded=status=="concluida";
        string? revisingUser=null;
        if(concluded)
        {
            var edit=await InspectionEditContext(client,token,id);
            revisingUser=edit.UserId;
        }
        var completedAt=concluded && i.TryGetProperty("concluida_em",out var previousDate)
            && previousDate.ValueKind==JsonValueKind.String
            ? previousDate.GetDateTimeOffset():DateTimeOffset.UtcNow;

        int sample=i.TryGetProperty("tamanho_amostra",out var sm)&&sm.ValueKind==JsonValueKind.Number?sm.GetInt32():0;
        int inspected=i.TryGetProperty("total_inspecionado",out var ti)&&ti.ValueKind==JsonValueKind.Number?ti.GetInt32():0;
        int nc=i.TryGetProperty("total_nao_conforme",out var tn)&&tn.ValueKind==JsonValueKind.Number?tn.GetInt32():0;
        int? re=i.TryGetProperty("limite_rejeicao",out var rr)&&rr.ValueKind==JsonValueKind.Number?rr.GetInt32():null;
        var reHit=re.HasValue&&nc>=re.Value;
        var pending=new List<string>();
        if(inspected<sample&&!reHit) pending.Add($"Amostragem incompleta: {inspected}/{sample}.");

        var itId=i.GetProperty("it_versao_id").GetString()!;
        var checks=await RestAsync(client,token,HttpMethod.Get,"it_checklist",$"select=id&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
        var checkResults=await RestAsync(client,token,HttpMethod.Get,"inspecao_checklist_resultados",$"select=checklist_id&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var checkCount=checks is {ValueKind:JsonValueKind.Array}?checks.Value.GetArrayLength():0;
        var checkDone=checkResults is {ValueKind:JsonValueKind.Array}?checkResults.Value.GetArrayLength():0;
        if(checkDone<checkCount) pending.Add($"{checkCount-checkDone} verificação(ões) sem preenchimento.");

        var dims=await RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",$"select=id&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
        var dimCount=dims is {ValueKind:JsonValueKind.Array}?dims.Value.GetArrayLength():0;
        var dimsDone=i.TryGetProperty("dimensionais_finalizados",out var df)&&df.ValueKind==JsonValueKind.True;
        if(dimCount>0&&!dimsDone) pending.Add("Dimensionais não marcados como concluídos.");

        var tests=await RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",$"select=id&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
        var testResults=await RestAsync(client,token,HttpMethod.Get,"inspecao_testes_resultados",$"select=teste_id&inspecao_id=eq.{Uri.EscapeDataString(id)}");
        var testCount=tests is {ValueKind:JsonValueKind.Array}?tests.Value.GetArrayLength():0;
        var testDone=testResults is {ValueKind:JsonValueKind.Array}?testResults.Value.GetArrayLength():0;
        if(testDone<testCount) pending.Add("Testes especiais incompletos.");

        // Pendências técnicas permanecem listadas, sem exigir revisão administrativa extra.
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {
                status="concluida",
                resultado=input.Resultado,
                observacoes=string.IsNullOrWhiteSpace(input.Observacoes)?null:input.Observacoes.Trim(),
                justificativa_decisao=reHit?(string.IsNullOrWhiteSpace(input.Observacoes)?null:input.Observacoes.Trim()):null,
                revisao_obrigatoria=false,
                revisado_em=(DateTimeOffset?)null,
                concluida_em=completedAt,
                documento_gerado_em=(DateTimeOffset?)null
            },"return=minimal");

        var groupId=i.GetProperty("grupo_inspecao_id").GetString();
        if(!string.IsNullOrWhiteSpace(groupId))
            await RestAsync(client,token,HttpMethod.Patch,"grupos_inspecao",$"id=eq.{Uri.EscapeDataString(groupId)}",new {status="concluido"},"return=minimal");

        if(concluded)
            await AuditCompletedInspectionEdit(client,token,id,revisingUser!,
                "retificacao_resultado_final",
                new {resultado_anterior=i.TryGetProperty("resultado",out var oldResult)?oldResult.ToString():null,
                    observacoes_anteriores=i.TryGetProperty("observacoes",out var oldObs)?oldObs.ToString():null},
                new {resultado=input.Resultado,observacoes=input.Observacoes,pendencias=pending},needsReview:false);
        return Results.Ok(new {data=new {pendencias=pending,re_atingido=reHit,retificado=concluded},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao concluir inspeção.",e.Message),statusCode:500);}
});

app.MapPost("/api/its/{id}/documento-revisao", async (Guid id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var user=await CurrentUserId(client,token);
        var (profile,ok)=FirstRow(await RestAsync(client,token,HttpMethod.Get,"profiles",$"select=perfil&id=eq.{Uri.EscapeDataString(user)}&ativo=is.true&limit=1"));
        if(!ok || profile!.Value.GetProperty("perfil").GetString() is not ("gestor" or "administrador"))
            return Results.Json(Error("Perfil sem autorização."),statusCode:403);
        var form=await request.ReadFormAsync();
        var file=form.Files.GetFile("file");
        if(file==null || file.Length==0 || !Guid.TryParse(form["controle"].ToString(),out var controle)
            || !DateOnly.TryParseExact(form["vigencia"].ToString(),"yyyy-MM-dd",out var inicio))
            return Results.Json(Error("Informe documento, vigência e revisão."),statusCode:400);
        var filter=$"select=id&id=eq.{id}&status=eq.rascunho&origem_revisao_id=not.is.null&arquivo_storage_path=is.null&controle_revisao=eq.{controle}";
        if(!FirstRow(await RestAsync(client,token,HttpMethod.Get,"it_versoes",filter)).found)
            return Results.Json(Error("Rascunho desatualizado. Reabra a revisão."),statusCode:409);
        var ext=Path.GetExtension(file.FileName).ToLowerInvariant();
        await using var stream=file.OpenReadStream();
        if(ext==".docx")
        {
            using var zip=new ZipArchive(stream,ZipArchiveMode.Read,true);
            if(zip.GetEntry("word/document.xml")==null || zip.GetEntry("[Content_Types].xml")==null)
                return Results.Json(Error("Documento Word inválido."),statusCode:400);
        }
        else if(ext==".pdf")
        {
            var signature=new byte[5];
            if(file.Length<5) return Results.Json(Error("PDF incompleto."),statusCode:400);
            await stream.ReadExactlyAsync(signature);
            if(System.Text.Encoding.ASCII.GetString(signature)!="%PDF-")
                return Results.Json(Error("Arquivo PDF inválido."),statusCode:400);
        }
        else return Results.Json(Error("Envie um DOCX ou PDF."),statusCode:400);
        stream.Position=0;
        var mime=ext==".pdf"?"application/pdf":"application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        var path=$"modelos-v2/{user}/{Guid.NewGuid()}{ext}";
        var url=$"{supabaseUrl}/storage/v1/object";
        using var upload=new HttpRequestMessage(HttpMethod.Post,$"{url}/it-documentos/{EncodedPath(path)}");
        ApplyAuth(upload,token);
        upload.Headers.TryAddWithoutValidation("x-upsert","false");
        upload.Content=new StreamContent(stream);
        upload.Content.Headers.ContentType=new MediaTypeHeaderValue(mime);
        using var written=await client.SendAsync(upload);
        if(!written.IsSuccessStatusCode)
            return Results.Json(Error("Falha ao armazenar o documento privado."),statusCode:502);
        using var check=new HttpRequestMessage(HttpMethod.Get,$"{url}/authenticated/it-documentos/{EncodedPath(path)}");
        ApplyAuth(check,token);
        using var stored=await client.SendAsync(check,HttpCompletionOption.ResponseHeadersRead);
        if(!stored.IsSuccessStatusCode)
            return Results.Json(Error("Arquivo enviado, mas a leitura não foi confirmada. Rascunho preservado."),statusCode:502);
        var changed=await RestAsync(client,token,HttpMethod.Patch,"it_versoes",filter,
            new {arquivo_storage_path=path,arquivo_nome=Path.GetFileName(file.FileName),arquivo_mime=mime,vigencia=inicio,status="em_revisao"},"return=representation");
        if(!FirstRow(changed).found)
            return Results.Json(Error("O arquivo foi enviado, mas o rascunho mudou. Confira a biblioteca."),statusCode:409);
        return Results.Ok(new {data=new {id},error=(object?)null});
    }
    catch(InvalidDataException){return Results.Json(Error("Documento inválido ou incompleto."),statusCode:400);}
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception){return Results.Json(Error("Não foi possível confirmar o vínculo. Consulte a revisão antes de reenviar."),statusCode:500);}
});

app.MapPost("/api/its/{id}/rascunho", async (Guid id, ItDraftInput input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(string.IsNullOrWhiteSpace(input.Versao))
            return Results.Json(Error("Informe a nova revisão."),statusCode:400);
        var result=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_clonar_it","",
            new {p_id=id,p_versao=input.Versao.Trim()});
        if(!Guid.TryParse(result?.ToString(),out var draftId)) throw new InvalidOperationException();
        return Results.Ok(new {data=new {id=draftId},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(InvalidOperationException e) when(e.Message.Contains("23505"))
    {return Results.Json(Error("Essa revisão já existe. Confira a biblioteca."),statusCode:409);}
    catch(InvalidOperationException e) when(e.Message.Contains("42501"))
    {return Results.Json(Error("Perfil sem permissão para criar revisão."),statusCode:403);}
    catch(Exception){return Results.Json(Error("Não foi possível confirmar a criação. Consulte a biblioteca."),statusCode:500);}
});

app.MapPost("/api/its/{id}/criterios", async (Guid id, ItCriteriaInput input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(input.Controle==Guid.Empty || input.Itens.ValueKind!=JsonValueKind.Array || input.Itens.GetArrayLength()==0)
            return Results.Json(Error("Informe a revisão e os critérios alterados."),statusCode:400);
        var result=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_editar_it","",
            new {p_id=id,p_controle=input.Controle,p_itens=input.Itens});
        if(!Guid.TryParse(result?.ToString(),out var marker)) throw new InvalidOperationException();
        return Results.Ok(new {data=new {controle_revisao=marker},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(InvalidOperationException e) when(e.Message.Contains("40001"))
    {return Results.Json(Error("Revisão alterada ou bloqueada. Confira suas anotações e reabra o editor."),statusCode:409);}
    catch(InvalidOperationException e) when(e.Message.Contains("42501"))
    {return Results.Json(Error("Perfil sem permissão para editar a revisão."),statusCode:403);}
    catch(InvalidOperationException e) when(e.Message.Contains("HTTP 400"))
    {return Results.Json(Error("Confira campos obrigatórios, classificação e limites dimensionais."),statusCode:422);}
    catch(Exception){return Results.Json(Error("Não foi possível confirmar a edição. Consulte a revisão."),statusCode:500);}
});

app.MapPost("/api/its/{id}/estruturar", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!Guid.TryParse(id,out var versionId))
            return Results.Json(Error("Versão inválida."),statusCode:400);
        var userId=await CurrentUserId(client,token);
        var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",$"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,authorized)=FirstRow(profiles);
        if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor"))
            return Results.Json(Error("A gestão de versões exige gestor ou administrador."),statusCode:403);
        var editable=await RestAsync(client,token,HttpMethod.Get,"it_versoes",$"select=id&id=eq.{versionId}&status=in.(rascunho,em_revisao)&origem_revisao_id=is.null&arquivo_storage_path=not.is.null&limit=1");
        if(!FirstRow(editable).found)
            return Results.Json(Error("Versão indisponível para edição. Cadastre uma nova revisão."),statusCode:409);
        var fn=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/estruturar-it");
        ApplyAuth(fn,token);
        fn.Content=JsonContent.Create(new {it_versao_id=id});
        var res=await client.SendAsync(fn);
        var raw=await res.Content.ReadAsStringAsync();
        object? data;
        try{data=JsonSerializer.Deserialize<JsonElement>(raw);}catch{data=new {message=raw};}
        if(!res.IsSuccessStatusCode)
            return Results.Ok(new {data=(object?)null,error=new {message="Não foi possível estruturar a IT.",details=raw}});
        return Results.Ok(new {data,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao estruturar IT.",e.Message),statusCode:500);}
});

app.MapGet("/api/its/{id}/revisao", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        // Ler o marcador antes dos itens. Qualquer edição posterior invalida o PATCH.
        var version=await RestAsync(client,token,HttpMethod.Get,"it_versoes",$"select=extracao_ia,controle_revisao&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (versionRow,found)=FirstRow(version);
        if(!found) return Results.Json(Error("Versão indisponível."),statusCode:404);
        var marker=versionRow!.Value.GetProperty("controle_revisao").GetString();
        var checks=RestAsync(client,token,HttpMethod.Get,"it_checklist",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        var dims=RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        var tests=RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",$"select=*&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        await Task.WhenAll(checks,dims,tests);
        JsonElement? extraction=versionRow.HasValue&&versionRow.Value.TryGetProperty("extracao_ia",out var ex)?ex.Clone():null;
        return Results.Ok(new {data=new {
            checklist=checks.Result,dimensionais=dims.Result,testes=tests.Result,extracao_ia=extraction,controle_revisao=marker
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar revisão da IT.",e.Message),statusCode:500);}
});


app.MapGet("/api/its/{id}/editor-oficial", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    // Read-only copy of an approved IT: never creates a revision or modifies the original.
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var versionRows=await RestAsync(client,token,HttpMethod.Get,"it_versoes",
            $"select=id,versao,status,vigencia,arquivo_nome,arquivo_storage_path,arquivo_mime,nivel_inspecao_padrao,regime_inspecao_padrao,tipo_plano_padrao,nqa_critico,nqa_grave,nqa_toleravel,instrucoes_trabalho(codigo,titulo)&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (version,found)=FirstRow(versionRows);
        if(!found)return Results.Json(Error("IT não localizada."),statusCode:404);
        var row=version!.Value;
        if(row.GetProperty("status").GetString()!="publicada")
            return Results.Json(Error("Somente versões oficiais publicadas podem ser reproduzidas no editor."),statusCode:409);
        var checks=RestAsync(client,token,HttpMethod.Get,"it_checklist",
            $"select=id,ordem,grupo,requisito,instrucao,classificacao_sugerida&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        var dimensions=RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",
            $"select=id,ordem,nome,unidade,minimo,alvo,maximo,observacao,tipo_referencia&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        var special=RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",
            $"select=id,ordem,nome,procedimento,criterio_aprovacao,destrutivo&it_versao_id=eq.{Uri.EscapeDataString(id)}&ativo=eq.true&order=ordem.asc");
        await Task.WhenAll(checks,dimensions,special);

        string documentText="";
        string? documentWarning=null;
        var storagePath=row.TryGetProperty("arquivo_storage_path",out var filePath)
            && filePath.ValueKind==JsonValueKind.String?filePath.GetString():null;
        if(string.IsNullOrWhiteSpace(storagePath))
            documentWarning="Esta versão não possui um arquivo Word original vinculado.";
        else if(!storagePath.EndsWith(".docx",StringComparison.OrdinalIgnoreCase))
            documentWarning="O documento original não está em formato Word (.docx).";
        else if(storagePath.Contains("..",StringComparison.Ordinal))
            documentWarning="O caminho do documento oficial é inválido.";
        else
        {
            try
            {
                using var msg=new HttpRequestMessage(HttpMethod.Get,
                    $"{supabaseUrl}/storage/v1/object/authenticated/it-documentos/{EncodedPath(storagePath)}");
                ApplyAuth(msg,token);
                using var res=await client.SendAsync(msg,HttpCompletionOption.ResponseHeadersRead);
                if(!res.IsSuccessStatusCode)
                    documentWarning="O arquivo Word original não pôde ser consultado. Os critérios estruturados continuam disponíveis.";
                else if(res.Content.Headers.ContentLength>12_000_000)
                    documentWarning="O arquivo Word é grande demais para extrair texto no editor.";
                else
                {
                    var bytes=await res.Content.ReadAsByteArrayAsync();
                    if(bytes.Length>12_000_000)throw new InvalidDataException("Word acima do limite permitido.");
                    using var memory=new MemoryStream(bytes);
                    using var archive=new ZipArchive(memory,ZipArchiveMode.Read);
                    var xmlFile=archive.GetEntry("word/document.xml");
                    if(xmlFile is null||xmlFile.Length>5_000_000)
                        throw new InvalidDataException("Corpo do documento ausente ou grande demais.");
                    using var xmlStream=xmlFile.Open();
                    var xml=XDocument.Load(xmlStream);
                    XNamespace w="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
                    var paragraphs=xml.Descendants(w+"p")
                        .Select(p=>string.Concat(p.Descendants(w+"t").Select(t=>t.Value)).Trim())
                        .Where(t=>t.Length>0).ToList();
                    documentText=string.Join("\n",paragraphs);
                    if(documentText.Length>30000)
                    {
                        documentText=documentText[..30000];
                        documentWarning="Texto extraído parcialmente: limite de 30 mil caracteres. Consulte o Word original para a versão integral.";
                    }
                    if(string.IsNullOrWhiteSpace(documentText))
                        documentWarning="Não foi possível extrair texto legível do Word original.";
                }
            }
            catch(Exception)
            {
                documentWarning="O texto do Word não pôde ser extraído. Os critérios oficiais continuam disponíveis.";
            }
        }
        return Results.Ok(new {data=new {
            versao=row,checklist=checks.Result,dimensionais=dimensions.Result,
            testes=special.Result,documento_texto=documentText,
            aviso_documento=documentWarning,
            fonte="Versão publicada do SGQ; texto do Word extraído sem formatação, imagens ou tabelas.",
            arquivo_storage_path=storagePath
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception){return Results.Json(Error("Falha ao preparar a IT oficial para o editor."),statusCode:500);}
});

app.MapGet("/api/inspecoes/{id}/chat", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var rows=await RestAsync(client,token,HttpMethod.Get,"inspecao_chat_mensagens",
            $"select=*&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=criado_em.asc");
        if(rows is {ValueKind:JsonValueKind.Array} && rows.Value.GetArrayLength()>0)
            return Results.Ok(new {data=rows,error=(object?)null});

        var intro="Modo chat iniciado. Você pode registrar unidades, verificações, testes e medições em linguagem natural. Fotos ficam para a etapa final da inspeção.";
        var created=await RestAsync(client,token,HttpMethod.Post,"inspecao_chat_mensagens","select=*",
            new {inspecao_id=id,autor="assistente",texto=intro,metadata=new {tipo="intro"}},"return=representation");
        return Results.Ok(new {data=created,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar o chat.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/chat", async (string id,InspectionChatRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        if(string.IsNullOrWhiteSpace(input.Message))
            return Results.Json(Error("Mensagem vazia."),statusCode:400);

        var inspectorRows=await RestAsync(client,token,HttpMethod.Post,"inspecao_chat_mensagens","select=*",
            new {inspecao_id=id,autor="inspetor",texto=input.Message.Trim(),metadata=new {}},"return=representation");
        var (inspectorMessage,imf)=FirstRow(inspectorRows);
        if(!imf) throw new InvalidOperationException("Falha ao salvar mensagem do inspetor.");

        JsonElement parsed;
        var degraded=false;
        try
        {
            var fn=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/sgq-inspecao-chat");
            ApplyAuth(fn,token);
            fn.Content=JsonContent.Create(new {message=input.Message.Trim(),context=input.Context});
            var res=await client.SendAsync(fn);
            var raw=await res.Content.ReadAsStringAsync();
            if(!res.IsSuccessStatusCode) throw new InvalidOperationException(raw);
            using var doc=JsonDocument.Parse(raw);
            parsed=doc.RootElement.Clone();
        }
        catch
        {
            degraded=true;
            using var fallback=JsonDocument.Parse("""{"reply":"Mensagem registrada. A IA não respondeu agora; os dados podem ser preenchidos pelo modo tradicional.","finishRequested":false,"checklistUpdates":[],"sampleResults":[],"testUpdates":[],"dimensionMeasurements":[],"degraded":true}""");
            parsed=fallback.RootElement.Clone();
        }

        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=it_versao_id,grupo_inspecao_id,tamanho_amostra&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inspection,insFound)=FirstRow(insRows);
        if(!insFound) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var itId=inspection!.Value.GetProperty("it_versao_id").GetString()!;
        var groupId=inspection.Value.GetProperty("grupo_inspecao_id").GetString()!;
        var sampleLimit=inspection.Value.TryGetProperty("tamanho_amostra",out var ss)&&ss.ValueKind==JsonValueKind.Number?ss.GetInt32():0;

        var checkRows=await RestAsync(client,token,HttpMethod.Get,"it_checklist",$"select=id&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
        var validChecks=new HashSet<string>(
            checkRows is {ValueKind:JsonValueKind.Array}
                ? checkRows.Value.EnumerateArray().Select(x=>x.GetProperty("id").GetString()!).Where(x=>!string.IsNullOrWhiteSpace(x))
                : [],
            StringComparer.OrdinalIgnoreCase);

        var linkRows=await RestAsync(client,token,HttpMethod.Get,"grupo_inspecao_itens",$"select=processo_item_id&grupo_inspecao_id=eq.{Uri.EscapeDataString(groupId)}");
        var validItems=new HashSet<string>(
            linkRows is {ValueKind:JsonValueKind.Array}
                ? linkRows.Value.EnumerateArray().Select(x=>x.GetProperty("processo_item_id").GetString()!).Where(x=>!string.IsNullOrWhiteSpace(x))
                : [],
            StringComparer.OrdinalIgnoreCase);

        if(parsed.TryGetProperty("checklistUpdates",out var checklistUpdates)&&checklistUpdates.ValueKind==JsonValueKind.Array)
        {
            foreach(var item in checklistUpdates.EnumerateArray())
            {
                var checkId=item.TryGetProperty("checklistId",out var ci)&&ci.ValueKind==JsonValueKind.String?ci.GetString():null;
                var result=item.TryGetProperty("result",out var rs)&&rs.ValueKind==JsonValueKind.String?rs.GetString():null;
                if(string.IsNullOrWhiteSpace(checkId)||!validChecks.Contains(checkId)||string.IsNullOrWhiteSpace(result)) continue;
                var severity=item.TryGetProperty("severity",out var se)&&se.ValueKind==JsonValueKind.String?se.GetString():null;
                var observation=item.TryGetProperty("observation",out var ob)&&ob.ValueKind==JsonValueKind.String?ob.GetString():null;
                await RestAsync(client,token,HttpMethod.Post,"inspecao_checklist_resultados",
                    "on_conflict=inspecao_id,checklist_id",
                    new {
                        inspecao_id=id,checklist_id=checkId,resultado=result,observacao=observation,
                        severidade_confirmada=result=="nao_conforme"?(string.IsNullOrWhiteSpace(severity)?"grave":severity):null,
                        registrado_por=userId,registrado_em=DateTimeOffset.UtcNow
                    },"resolution=merge-duplicates,return=minimal");
            }
        }

        if(parsed.TryGetProperty("sampleResults",out var sampleResults)&&sampleResults.ValueKind==JsonValueKind.Array)
        {
            var currentRows=await RestAsync(client,token,HttpMethod.Get,"inspecao_registros",$"select=sequencia,conforme&inspecao_id=eq.{Uri.EscapeDataString(id)}&order=sequencia.asc");
            var seq=0;
            if(currentRows is {ValueKind:JsonValueKind.Array})
                foreach(var row in currentRows.Value.EnumerateArray())
                    if(row.TryGetProperty("sequencia",out var sq)&&sq.ValueKind==JsonValueKind.Number) seq=Math.Max(seq,sq.GetInt32());

            foreach(var item in sampleResults.EnumerateArray())
            {
                if(sampleLimit>0 && seq>=sampleLimit) break;
                var conforme=item.TryGetProperty("conforme",out var cf)&&cf.ValueKind==JsonValueKind.True;
                string? checkId=item.TryGetProperty("checklistId",out var ci)&&ci.ValueKind==JsonValueKind.String?ci.GetString():null;
                string? description=item.TryGetProperty("description",out var ds)&&ds.ValueKind==JsonValueKind.String?ds.GetString():null;
                if(!conforme && (string.IsNullOrWhiteSpace(checkId)||!validChecks.Contains(checkId)||string.IsNullOrWhiteSpace(description))) continue;
                seq++;

                var regRows=await RestAsync(client,token,HttpMethod.Post,"inspecao_registros","select=id",
                    new {inspecao_id=id,sequencia=seq,conforme,observacao=conforme?"Registrado pelo modo chat":description},"return=representation");
                var (reg,rf)=FirstRow(regRows);
                if(!rf) continue;

                if(!conforme)
                {
                    var processItemId=item.TryGetProperty("processoItemId",out var pi)&&pi.ValueKind==JsonValueKind.String?pi.GetString():null;
                    if(!string.IsNullOrWhiteSpace(processItemId)&&!validItems.Contains(processItemId)) processItemId=null;
                    var severity=item.TryGetProperty("severity",out var sv)&&sv.ValueKind==JsonValueKind.String?sv.GetString():"grave";
                    var ncSeverity=severity=="critico"?"critica":severity=="toleravel"?"leve":"maior";
                    await RestAsync(client,token,HttpMethod.Post,"inspecao_nao_conformidades","",
                        new {
                            inspecao_id=id,inspecao_registro_id=reg!.Value.GetProperty("id").GetString(),
                            processo_item_id=processItemId,checklist_id=checkId,descricao=description,
                            severidade=ncSeverity,tipo="amostragem_chat"
                        },"return=minimal");
                    await RestAsync(client,token,HttpMethod.Post,"inspecao_checklist_resultados",
                        "on_conflict=inspecao_id,checklist_id",
                        new {
                            inspecao_id=id,checklist_id=checkId,resultado="nao_conforme",
                            severidade_confirmada=severity,observacao=description,
                            registrado_por=userId,registrado_em=DateTimeOffset.UtcNow
                        },"resolution=merge-duplicates,return=minimal");
                }
            }

            var all=await RestAsync(client,token,HttpMethod.Get,"inspecao_registros",$"select=conforme&inspecao_id=eq.{Uri.EscapeDataString(id)}");
            var total=all is {ValueKind:JsonValueKind.Array}?all.Value.GetArrayLength():0;
            var nc=all is {ValueKind:JsonValueKind.Array}?all.Value.EnumerateArray().Count(x=>x.TryGetProperty("conforme",out var cf)&&cf.ValueKind==JsonValueKind.False):0;
            await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
                new {total_inspecionado=total,total_conforme=total-nc,total_nao_conforme=nc},"return=minimal");
        }

        if(parsed.TryGetProperty("testUpdates",out var testUpdates)&&testUpdates.ValueKind==JsonValueKind.Array)
        {
            var tests=await RestAsync(client,token,HttpMethod.Get,"it_testes_especiais",$"select=id&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
            var validTests=new HashSet<string>(
                tests is {ValueKind:JsonValueKind.Array}?tests.Value.EnumerateArray().Select(x=>x.GetProperty("id").GetString()!).Where(x=>!string.IsNullOrWhiteSpace(x)):[],
                StringComparer.OrdinalIgnoreCase);
            foreach(var item in testUpdates.EnumerateArray())
            {
                var testId=item.TryGetProperty("testId",out var ti)&&ti.ValueKind==JsonValueKind.String?ti.GetString():null;
                var result=item.TryGetProperty("result",out var tr)&&tr.ValueKind==JsonValueKind.String?tr.GetString():null;
                if(string.IsNullOrWhiteSpace(testId)||!validTests.Contains(testId)||string.IsNullOrWhiteSpace(result)) continue;
                await RestAsync(client,token,HttpMethod.Post,"inspecao_testes_resultados","on_conflict=inspecao_id,teste_id",
                    new {inspecao_id=id,teste_id=testId,resultado=result,registrado_por=userId,registrado_em=DateTimeOffset.UtcNow},
                    "resolution=merge-duplicates,return=minimal");
            }
        }

        if(parsed.TryGetProperty("dimensionMeasurements",out var measurements)&&measurements.ValueKind==JsonValueKind.Array)
        {
            var paramRows=await RestAsync(client,token,HttpMethod.Get,"it_parametros_dimensionais",$"select=id,unidade&it_versao_id=eq.{Uri.EscapeDataString(itId)}&ativo=eq.true");
            var validParams=new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
            if(paramRows is {ValueKind:JsonValueKind.Array})
                foreach(var p in paramRows.Value.EnumerateArray())
                {
                    var pid=p.GetProperty("id").GetString();
                    if(!string.IsNullOrWhiteSpace(pid)) validParams[pid]=p.TryGetProperty("unidade",out var un)&&un.ValueKind==JsonValueKind.String?un.GetString():null;
                }

            foreach(var item in measurements.EnumerateArray())
            {
                var paramId=item.TryGetProperty("parametroId",out var pm)&&pm.ValueKind==JsonValueKind.String?pm.GetString():null;
                var processItemId=item.TryGetProperty("processoItemId",out var pi)&&pi.ValueKind==JsonValueKind.String?pi.GetString():null;
                if(string.IsNullOrWhiteSpace(paramId)||!validParams.ContainsKey(paramId)||string.IsNullOrWhiteSpace(processItemId)||!validItems.Contains(processItemId)) continue;
                if(!item.TryGetProperty("value",out var vl)||vl.ValueKind!=JsonValueKind.Number) continue;
                var value=vl.GetDecimal();

                var cfgRows=await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensional_configuracoes",
                    $"select=nao_aplicavel,unidade,minimo_aceitavel,maximo_aceitavel&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(processItemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}&limit=1");
                var (cfg,cfgFound)=FirstRow(cfgRows);
                if(cfgFound&&cfg!.Value.TryGetProperty("nao_aplicavel",out var na)&&na.ValueKind==JsonValueKind.True) continue;

                var current=await RestAsync(client,token,HttpMethod.Get,"inspecao_dimensionais",
                    $"select=sequencia_amostra&inspecao_id=eq.{Uri.EscapeDataString(id)}&processo_item_id=eq.{Uri.EscapeDataString(processItemId)}&parametro_id=eq.{Uri.EscapeDataString(paramId)}");
                var used=new HashSet<int>();
                if(current is {ValueKind:JsonValueKind.Array})
                    foreach(var r in current.Value.EnumerateArray())
                        if(r.TryGetProperty("sequencia_amostra",out var sq)&&sq.ValueKind==JsonValueKind.Number) used.Add(sq.GetInt32());
                var seq=Enumerable.Range(1,10).FirstOrDefault(x=>!used.Contains(x));
                if(seq==0) continue;

                decimal? min=null,max=null;
                string? unit=validParams[paramId];
                if(cfgFound)
                {
                    if(cfg!.Value.TryGetProperty("minimo_aceitavel",out var mn)&&mn.ValueKind==JsonValueKind.Number) min=mn.GetDecimal();
                    if(cfg.Value.TryGetProperty("maximo_aceitavel",out var mx)&&mx.ValueKind==JsonValueKind.Number) max=mx.GetDecimal();
                    if(cfg.Value.TryGetProperty("unidade",out var un)&&un.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(un.GetString())) unit=un.GetString();
                }
                if(item.TryGetProperty("unit",out var iu)&&iu.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(iu.GetString())) unit=iu.GetString();
                bool? conforme=min is null&&max is null?null:(min is null||value>=min)&&(max is null||value<=max);
                await RestAsync(client,token,HttpMethod.Post,"inspecao_dimensionais",
                    "on_conflict=inspecao_id,processo_item_id,parametro_id,sequencia_amostra",
                    new {inspecao_id=id,processo_item_id=processItemId,parametro_id=paramId,sequencia_amostra=seq,valor=value,unidade=unit,conforme},
                    "resolution=merge-duplicates,return=minimal");
            }
        }

        var reply=parsed.TryGetProperty("reply",out var rp)&&rp.ValueKind==JsonValueKind.String?rp.GetString():"Registro interpretado.";
        var finishRequested=parsed.TryGetProperty("finishRequested",out var fr)&&fr.ValueKind==JsonValueKind.True;
        var assistantRows=await RestAsync(client,token,HttpMethod.Post,"inspecao_chat_mensagens","select=*",
            new {
                inspecao_id=id,autor="assistente",texto=reply,
                metadata=new {
                    checklistUpdates=parsed.TryGetProperty("checklistUpdates",out var cu)?cu:(JsonElement?)null,
                    sampleResults=parsed.TryGetProperty("sampleResults",out var sr)?sr:(JsonElement?)null,
                    testUpdates=parsed.TryGetProperty("testUpdates",out var tu)?tu:(JsonElement?)null,
                    dimensionMeasurements=parsed.TryGetProperty("dimensionMeasurements",out var dm)?dm:(JsonElement?)null,
                    finishRequested,
                    degraded=degraded||(parsed.TryGetProperty("degraded",out var dg)&&dg.ValueKind==JsonValueKind.True)
                }
            },"return=representation");
        var (assistantMessage,amf)=FirstRow(assistantRows);

        return Results.Ok(new {data=new {
            inspectorMessage,
            assistantMessage=amf?assistantMessage:(object?)null,
            finishRequested,
            degraded
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao processar mensagem da inspeção.",e.Message),statusCode:500);}
});

// Mobile photo mode: only the inspection identity and existing evidence.
// Keep the full checklist, measurements, stock and document generation off this route.
app.MapGet("/api/mobile/fotos/inspecoes/{id}", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var rows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,numero,status,excluido_em,grupos_inspecao(id,processo_id,processos(id,excluido_em))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (ins,found)=FirstRow(rows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var record=ins!.Value;
        var status=record.GetProperty("status").GetString();
        if(status is "cancelada")return Results.Json(Error("Esta inspeção está cancelada."),statusCode:409);
        var group=record.GetProperty("grupos_inspecao");
        if(group.ValueKind!=JsonValueKind.Object || !group.TryGetProperty("processos",out var process)
           || process.ValueKind!=JsonValueKind.Object ||
           (process.TryGetProperty("excluido_em",out var archived)&&archived.ValueKind!=JsonValueKind.Null))
            return Results.Json(Error("Processo arquivado ou indisponível."),statusCode:409);

        var photos=await RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",
            $"select=id,storage_path,legenda,criado_em&inspecao_id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&order=criado_em.asc");
        return Results.Ok(new {data=new {
            inspecao=new {id,numero=record.GetProperty("numero").GetString(),status},
            photos=photos
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar fotos da inspeção.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/fotos/registrar", async (string id,RegisterInspectionPhotosRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var inspectionRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupos_inspecao(id,processos(id,excluido_em))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (ins,found)=FirstRow(inspectionRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var record=ins!.Value;
        if(record.GetProperty("status").GetString() is "cancelada")
            return Results.Json(Error("Esta inspeção está cancelada."),statusCode:409);
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var (profile,authorized)=FirstRow(profileRows);
        if(!authorized || profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para alterar fotos."),statusCode:403);
        var group=record.GetProperty("grupos_inspecao");
        if(group.ValueKind!=JsonValueKind.Object || !group.TryGetProperty("processos",out var process) ||
           process.ValueKind!=JsonValueKind.Object ||
           (process.TryGetProperty("excluido_em",out var archived)&&archived.ValueKind!=JsonValueKind.Null))
            return Results.Json(Error("Processo arquivado ou indisponível."),statusCode:409);
        var incoming=input.Fotos??[];
        if(incoming.Count>80)return Results.Json(Error("Envie no máximo 80 fotos por lote."),statusCode:400);
        var valid=new List<RegisterInspectionPhotoItem>();
        var paths=new HashSet<string>(StringComparer.Ordinal);
        foreach(var photo in incoming)
        {
            if(string.IsNullOrWhiteSpace(photo.StoragePath))continue;
            if(photo.Legenda?.Trim().Length>300)
                return Results.Json(Error("Legenda com mais de 300 caracteres."),statusCode:400);
            if(!photo.StoragePath.StartsWith(id+"/gerais/",StringComparison.Ordinal))
                return Results.Json(Error("A foto não pertence a esta inspeção."),statusCode:400);
            if(paths.Add(photo.StoragePath))valid.Add(photo);
        }
        // Verify each object with the authenticated Storage API before inserting
        // any evidence row. A broken upload must never appear as a saved photo.
        // Limit parallel HEAD calls so a large mobile batch does not overwhelm
        // the Storage service. Retry only a 404 once for immediate post-upload lag.
        if(valid.Count>0)
        {
            using var gate=new SemaphoreSlim(4);
            var checks=await Task.WhenAll(valid.Select(async photo=>{
                await gate.WaitAsync();
                try{
                    var result=await InspectionPhotoExists(client,token,photo.StoragePath);
                    if(!result.Exists && result.Status==404)
                    {
                        await Task.Delay(150);
                        result=await InspectionPhotoExists(client,token,photo.StoragePath);
                    }
                    return result;
                }
                finally{gate.Release();}
            }));
            if(checks.Any(x=>x.Status==401 || x.Status==403))
                return Results.Json(Error("Sem permissão para acessar uma das fotografias."),statusCode:403);
            if(checks.Any(x=>x.Status==429 || x.Status>=500))
                return Results.Json(Error("O armazenamento de fotos está temporariamente indisponível. Reenvie o registro sem repetir a contagem."),statusCode:503);
            if(checks.Any(x=>!x.Exists))
                return Results.Json(Error("Uma ou mais fotos ainda não estão disponíveis no armazenamento. Verifique o envio e tente registrar novamente."),statusCode:409);
        }
        // DB unique index (inspecao_id,storage_path) + ignore-duplicates makes batch
        // upload idempotent, including client retry after a lost network response.
        if(valid.Count>0)
        {
            var rows=valid.Select(p=>new {
                inspecao_id=id,storage_path=p.StoragePath,
                legenda=string.IsNullOrWhiteSpace(p.Legenda)?null:p.Legenda.Trim()
            }).ToArray();
            await RestAsync(client,token,HttpMethod.Post,"inspecao_fotos",
                "on_conflict=inspecao_id,storage_path",rows,
                "resolution=ignore-duplicates,return=minimal");
            foreach(var photo in valid.Where(p=>!string.IsNullOrWhiteSpace(p.ProductId) &&
                !string.IsNullOrWhiteSpace(p.ProductPhotoPath)))
            {
                await RestAsync(client,token,HttpMethod.Patch,"produtos",
                    $"id=eq.{Uri.EscapeDataString(photo.ProductId!)}",
                    new {foto_principal_path=photo.ProductPhotoPath,atualizado_em=DateTimeOffset.UtcNow},
                    "return=minimal");
            }
        }
        var saved=valid.Count;
        if(saved>0)
        {
            // Newly uploaded evidence must appear in the next generated Word.
            await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
                $"id=eq.{Uri.EscapeDataString(id)}",
                new {documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        }
        return Results.Ok(new {data=new {salvas=saved},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao registrar fotos da inspeção.",e.Message),statusCode:500);}
});

// The mobile camera intentionally saves evidence without a caption.
// Inspectors can complete or revise each caption on the desktop before finalizing.
app.MapPut("/api/inspecoes/{id}/fotos/{photoId}/legenda", async (
    string id,string photoId,PhotoCaptionRequest input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _)||!Guid.TryParse(photoId,out _))
            return Results.Json(Error("Identificador de foto inválido."),statusCode:400);
        var caption=input.Legenda?.Trim();
        if(caption?.Length>300)
            return Results.Json(Error("Legenda com mais de 300 caracteres."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var (profile,authorized)=FirstRow(profileRows);
        if(!authorized || profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para editar legendas."),statusCode:403);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupos_inspecao(processos(excluido_em))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (inspection,found)=FirstRow(insRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(inspection!.Value.GetProperty("status").GetString() is "cancelada")
            return Results.Json(Error("Esta inspeção não permite editar fotos."),statusCode:409);
        var group=inspection.Value.GetProperty("grupos_inspecao");
        if(group.ValueKind!=JsonValueKind.Object || !group.TryGetProperty("processos",out var process)
            || process.ValueKind!=JsonValueKind.Object
            || (process.TryGetProperty("excluido_em",out var archived)&&archived.ValueKind!=JsonValueKind.Null))
            return Results.Json(Error("Processo arquivado ou indisponível."),statusCode:409);
        var query=$"inspecao_id=eq.{Uri.EscapeDataString(id)}&id=eq.{Uri.EscapeDataString(photoId)}";
        var current=await RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",
            "select=id&"+query+"&limit=1");
        var (_,existing)=FirstRow(current);
        if(!existing)return Results.Json(Error("Foto não encontrada nesta inspeção."),statusCode:404);
        await RestAsync(client,token,HttpMethod.Patch,"inspecao_fotos",query,
            new {legenda=string.IsNullOrWhiteSpace(caption)?null:caption},"return=minimal");
        // A caption changes the Word evidence; do not reuse a cached report.
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}",
            new {documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        return Results.Ok(new{data=new{id=photoId,legenda=caption??""},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível atualizar a legenda da foto.",e.Message),statusCode:500);}
});

// Photo changes preserve original files and audit the change rather than deleting
// evidence permanently. The report and gallery show only active photo rows.
app.MapPost("/api/inspecoes/{id}/fotos/{photoId}/remover", async(
    string id,string photoId,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _)||!Guid.TryParse(photoId,out _))
            return Results.Json(Error("Foto ou inspeção inválida."),statusCode:400);
        var token=Token(request);var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var (profile,authorized)=FirstRow(profileRows);
        if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para remover fotos."),statusCode:403);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupos_inspecao(processos(excluido_em))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(ins!.Value.GetProperty("status").GetString() is "cancelada")
            return Results.Json(Error("Inspeção cancelada."),statusCode:409);
        var group=ins.Value.GetProperty("grupos_inspecao");
        if(group.ValueKind!=JsonValueKind.Object||!group.TryGetProperty("processos",out var process)||
           process.ValueKind!=JsonValueKind.Object||
           (process.TryGetProperty("excluido_em",out var archived)&&archived.ValueKind!=JsonValueKind.Null))
            return Results.Json(Error("FST arquivado ou indisponível."),statusCode:409);
        var photoQuery=$"inspecao_id=eq.{Uri.EscapeDataString(id)}&id=eq.{Uri.EscapeDataString(photoId)}&excluido_em=is.null";
        var before=await RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",
            "select=id,storage_path,legenda,nc_id&"+photoQuery+"&limit=1");
        var (original,exists)=FirstRow(before);
        if(!exists)return Results.Json(Error("Esta foto não está ativa nesta inspeção."),statusCode:404);
        var updated=await RestAsync(client,token,HttpMethod.Patch,"inspecao_fotos",
            "select=id&"+photoQuery,
            new{excluido_em=DateTimeOffset.UtcNow,excluido_por=userId},"return=representation");
        if(!FirstRow(updated).found)return Results.Json(Error("Não foi possível remover a foto."),statusCode:409);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}",
            new{documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        try{
            await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                new{usuario_id=userId,entidade="inspecao_fotos",entidade_id=photoId,
                    acao="remocao_foto",dados=new{inspecao_id=id,antes=original,registrado_em=DateTimeOffset.UtcNow}},
                "return=minimal");
        }catch(Exception e){app.Logger.LogWarning(e,"Photo removal audit log failed {PhotoId}",photoId);}
        return Results.Ok(new{data=new{ok=true,foto_id=photoId},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível remover a foto.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/fotos/{photoId}/substituir", async(
    string id,string photoId,RegisterInspectionPhotoItem input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _)||!Guid.TryParse(photoId,out _))
            return Results.Json(Error("Foto ou inspeção inválida."),statusCode:400);
        var path=(input.StoragePath??"").Trim();
        if(!path.StartsWith(id+"/gerais/",StringComparison.Ordinal)||input.Legenda?.Length>300)
            return Results.Json(Error("Selecione uma foto válida desta inspeção."),statusCode:400);
        var token=Token(request);var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var (profile,authorized)=FirstRow(profileRows);
        if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para substituir fotos."),statusCode:403);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupos_inspecao(processos(excluido_em))&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(ins!.Value.GetProperty("status").GetString() is "cancelada")
            return Results.Json(Error("Inspeção cancelada."),statusCode:409);
        var group=ins.Value.GetProperty("grupos_inspecao");
        if(group.ValueKind!=JsonValueKind.Object||!group.TryGetProperty("processos",out var process)||
           process.ValueKind!=JsonValueKind.Object||
           (process.TryGetProperty("excluido_em",out var archived)&&archived.ValueKind!=JsonValueKind.Null))
            return Results.Json(Error("FST arquivado ou indisponível."),statusCode:409);
        var photoQuery=$"inspecao_id=eq.{Uri.EscapeDataString(id)}&id=eq.{Uri.EscapeDataString(photoId)}&excluido_em=is.null";
        var before=await RestAsync(client,token,HttpMethod.Get,"inspecao_fotos",
            "select=id,storage_path,legenda,nc_id&"+photoQuery+"&limit=1");
        var (original,exists)=FirstRow(before);
        if(!exists)return Results.Json(Error("Foto original não encontrada nesta inspeção."),statusCode:404);
        var ncId=original!.Value.TryGetProperty("nc_id",out var ncProp)&&ncProp.ValueKind==JsonValueKind.String?ncProp.GetString():null;
        // Never archive valid original evidence in favor of an upload which
        // has no actual object in private Storage.
        var replacementCheck=await InspectionPhotoExists(client,token,path);
        if(replacementCheck.Status==401 || replacementCheck.Status==403)
            return Results.Json(Error("Sem permissão para acessar a foto de substituição."),statusCode:403);
        if(replacementCheck.Status==429 || replacementCheck.Status>=500)
            return Results.Json(Error("Armazenamento temporariamente indisponível. A foto original foi preservada."),statusCode:503);
        if(!replacementCheck.Exists)
            return Results.Json(Error("Foto de substituição não encontrada no armazenamento. A foto original permanece ativa."),statusCode:409);
        // Insert replacement BEFORE archiving the old photo. If the insertion
        // fails, the original evidence remains available and unchanged.
        var inserted=await RestAsync(client,token,HttpMethod.Post,"inspecao_fotos","select=id",
            new{inspecao_id=id,storage_path=path,
                legenda=string.IsNullOrWhiteSpace(input.Legenda)?null:input.Legenda.Trim(),
                nc_id=ncId},"return=representation");
        var (created,createdOk)=FirstRow(inserted);
        if(!createdOk)return Results.Json(Error("A nova foto não pôde ser registrada."),statusCode:409);
        var newId=created!.Value.GetProperty("id").GetString()!;
        var archivedRows=await RestAsync(client,token,HttpMethod.Patch,"inspecao_fotos",
            "select=id&"+photoQuery,
            new{excluido_em=DateTimeOffset.UtcNow,excluido_por=userId,substituida_por=newId},
            "return=representation");
        if(!FirstRow(archivedRows).found)
            return Results.Json(Error("A foto nova foi registrada, mas a anterior continua ativa. Atualize a galeria antes de tentar novamente."),statusCode:409);
        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
            $"id=eq.{Uri.EscapeDataString(id)}",
            new{documento_gerado_em=(DateTimeOffset?)null},"return=minimal");
        try{
            await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                new{usuario_id=userId,entidade="inspecao_fotos",entidade_id=photoId,
                    acao="substituicao_foto",dados=new{inspecao_id=id,antes=original,
                        novo_id=newId,novo_caminho=path,registrado_em=DateTimeOffset.UtcNow}},
                "return=minimal");
        }catch(Exception e){app.Logger.LogWarning(e,"Photo replacement audit log failed {PhotoId}",photoId);}
        return Results.Ok(new{data=new{ok=true,foto_id=newId,substituida=photoId},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível substituir a foto.",e.Message),statusCode:500);}
});

// Situação consolidada do Word: consulta os dados efetivamente gravados,
 // sem confiar no status ou nos campos que estão apenas no navegador.
app.MapGet("/api/processos/{id}/laudo-status", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        if(!Guid.TryParse(id,out _))return Results.Json(Error("FST inválido."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var entryId=request.Query["entrada"].ToString();
        var statusUrl=$"{auditDocsUrl}/process-report-status/{Uri.EscapeDataString(id)}";
        if(!string.IsNullOrWhiteSpace(entryId))statusUrl+="?entrada="+Uri.EscapeDataString(entryId);
        using var msg=new HttpRequestMessage(HttpMethod.Get,statusUrl);
        msg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var response=await client.SendAsync(msg);
        var raw=await response.Content.ReadAsStringAsync();
        if(!response.IsSuccessStatusCode)
            return Results.Json(Error("Não foi possível verificar as pendências do laudo.",
                raw[..Math.Min(raw.Length,300)]),statusCode:(int)response.StatusCode);
        var data=JsonSerializer.Deserialize<JsonElement>(raw);
        return Results.Ok(new{data,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha na verificação do laudo.",e.Message),statusCode:503);}
});

app.MapPost("/api/inspecoes/{id}/laudo", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inspeção inválida."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);

        // Name supplied by the operator when the inspection has multiple SKUs.
        var collectionName=request.Query["nomeConjunto"].ToString().Trim();
        if(collectionName.Length>100)
            return Results.Json(Error("O nome do conjunto deve ter até 100 caracteres."),statusCode:400);
        // Compatibilidade com frontends em cache: o download padrão de qualquer
        // entrada associada ao FST deve usar o Word consolidado A+B.
        // Saída isolada é uma opção EXPLÍCITA para futuras inspeções independentes.
        var inspectionRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=grupo_inspecao_id,grupos_inspecao(processo_id)&id=eq.{Uri.EscapeDataString(id)}&excluido_em=is.null&limit=1");
        var (inspection,found)=FirstRow(inspectionRows);
        if(!found)return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        var group=inspection!.Value.GetProperty("grupos_inspecao");
        var parentId=group.ValueKind==JsonValueKind.Object
            && group.TryGetProperty("processo_id",out var parent)
            && parent.ValueKind==JsonValueKind.String?parent.GetString():null;
        var generateCombined=!string.IsNullOrWhiteSpace(parentId)
            && !string.Equals(request.Query["individual"],"1",StringComparison.Ordinal);
        // Generate the official template on demand and send it straight to the browser.
        // Supabase Storage is NOT required; do not re-use stale laudo records.
        HttpResponseMessage? res=null;
        byte[] bytes=[];
        var delays=new[]{1200,2000,3500,5000};
        for(var attempt=0;attempt<delays.Length;attempt++)
        {
            using var msg=new HttpRequestMessage(HttpMethod.Get,
                generateCombined
                    ? $"{auditDocsUrl}/generate-process/{Uri.EscapeDataString(parentId!)}"
                    : $"{auditDocsUrl}/generate-inspection/{Uri.EscapeDataString(id)}"+
                        (string.IsNullOrWhiteSpace(collectionName)?"":$"?nome_conjunto={Uri.EscapeDataString(collectionName)}"));
            msg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            res=await client.SendAsync(msg);
            bytes=await res.Content.ReadAsByteArrayAsync();
            var retry=(int)res.StatusCode is 502 or 503 or 504;
            if(!retry || attempt==delays.Length-1)break;
            res.Dispose();
            res=null;
            await Task.Delay(delays[attempt]);
        }
        if(res is null || !res.IsSuccessStatusCode)
        {
            if(res is not null && (int)res.StatusCode is not (502 or 503 or 504))
                return Results.Text(Encoding.UTF8.GetString(bytes),"application/json",statusCode:(int)res.StatusCode);
            return Results.Json(Error("Não foi possível gerar o Word agora.","O serviço de documentos está indisponível."),statusCode:503);
        }
        using(res)
        {
            if(bytes.Length<100 || bytes[0]!=0x50 || bytes[1]!=0x4B)
                return Results.Json(Error("O serviço não retornou um Word válido."),statusCode:502);
            var contentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            var fileName=res.Headers.TryGetValues("X-SGQ-File-Name",out var names)
                ? Uri.UnescapeDataString(names.FirstOrDefault()??"")
                : "";
            if(string.IsNullOrWhiteSpace(fileName)||!fileName.EndsWith(".docx",StringComparison.OrdinalIgnoreCase))
                fileName=$"Inspecao-{id}.docx";
            return Results.File(bytes,contentType,fileName);
        }
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao gerar Word pelo modelo oficial da IT.",e.Message),statusCode:500);}
});

app.MapPost("/api/processos/{id}/laudo", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        if(!Guid.TryParse(id,out _))return Results.Json(Error("FST inválido."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);

        // Generate the official template on demand and send it straight to the browser.
        // Supabase Storage is NOT required; do not re-use stale laudo records.
        HttpResponseMessage? res=null;
        byte[] bytes=[];
        var delays=new[]{1200,2000,3500,5000};
        for(var attempt=0;attempt<delays.Length;attempt++)
        {
            using var msg=new HttpRequestMessage(HttpMethod.Get,
                $"{auditDocsUrl}/generate-process/{Uri.EscapeDataString(id)}");
            msg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            res=await client.SendAsync(msg);
            bytes=await res.Content.ReadAsByteArrayAsync();
            var retry=(int)res.StatusCode is 502 or 503 or 504;
            if(!retry || attempt==delays.Length-1)break;
            res.Dispose();
            res=null;
            await Task.Delay(delays[attempt]);
        }
        if(res is null || !res.IsSuccessStatusCode)
        {
            if(res is not null && (int)res.StatusCode is not (502 or 503 or 504))
                return Results.Text(Encoding.UTF8.GetString(bytes),"application/json",statusCode:(int)res.StatusCode);
            return Results.Json(Error("Não foi possível gerar o Word agora.","O serviço de documentos está indisponível."),statusCode:503);
        }
        using(res)
        {
            if(bytes.Length<100 || bytes[0]!=0x50 || bytes[1]!=0x4B)
                return Results.Json(Error("O serviço não retornou um Word válido."),statusCode:502);
            var contentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            var fileName=res.Headers.TryGetValues("X-SGQ-File-Name",out var names)
                ? Uri.UnescapeDataString(names.FirstOrDefault()??"")
                : "";
            if(string.IsNullOrWhiteSpace(fileName)||!fileName.EndsWith(".docx",StringComparison.OrdinalIgnoreCase))
                fileName=$"Inspecao-{id}.docx";
            return Results.File(bytes,contentType,fileName);
        }
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao gerar Word pelo modelo oficial da IT.",e.Message),statusCode:500);}
});

// Optional Power Automate delivery generates fresh bytes on demand as well.
// Neither ordinary downloads nor SharePoint uploads depend on a laudos storage object.
// POST via SGQ: documento armazenado no Supabase -> Power Automate -> SharePoint.
// A URL HTTP do fluxo deve ser cadastrada exclusivamente no Render (nunca no frontend).
app.MapPost("/api/inspecoes/{id}/enviar-automate", async (string id,HttpRequest request,IHttpClientFactory factory) =>
{
    var webhook=Environment.GetEnvironmentVariable("POWER_AUTOMATE_SGQ_WEBHOOK_URL");
    if(string.IsNullOrWhiteSpace(webhook))
        return Results.Json(Error("Power Automate não configurado. Defina POWER_AUTOMATE_SGQ_WEBHOOK_URL no Render."),statusCode:503);
    if(!Uri.TryCreate(webhook,UriKind.Absolute,out var hookUri) || hookUri.Scheme!=Uri.UriSchemeHttps)
        return Results.Json(Error("A URL do Power Automate deve usar HTTPS."),statusCode:503);
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&limit=1");
        var (profile,exists)=FirstRow(profileRows);
        var role=exists&&profile!.Value.TryGetProperty("perfil",out var rp)?rp.GetString():null;
        if(!exists || role is not ("administrador" or "gestor" or "inspetor")
            || profile!.Value.GetProperty("ativo").ValueKind!=JsonValueKind.True)
            return Results.Json(Error("Sem permissão para exportar documentos."),statusCode:403);
        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,status,grupo_inspecao_id,grupos_inspecao(subprocesso_codigo,processo_id,processos(codigo,cliente))&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);
        if(ins!.Value.GetProperty("status").GetString()!="concluida")
            return Results.Json(Error("Conclua a inspeção antes de enviar o Word."),statusCode:409);
        var group=ins.Value.GetProperty("grupos_inspecao");
        var isSubprocess=group.ValueKind==JsonValueKind.Object &&
            group.TryGetProperty("subprocesso_codigo",out var suffix) &&
            suffix.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(suffix.GetString());
        var parentId=isSubprocess && group.TryGetProperty("processo_id",out var parentProp)
            ? parentProp.GetString():null;
        if(isSubprocess&&!Guid.TryParse(parentId,out _))
            return Results.Json(Error("FST principal não identificado para o laudo único."),statusCode:409);
        byte[] bytes;
        string fileName;
        using(var generateMsg=new HttpRequestMessage(HttpMethod.Get,
            isSubprocess
                ? $"{auditDocsUrl}/generate-process/{Uri.EscapeDataString(parentId!)}"
                : $"{auditDocsUrl}/generate-inspection/{Uri.EscapeDataString(id)}"))
        {
            generateMsg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var documentRes=await client.SendAsync(generateMsg);
            if(!documentRes.IsSuccessStatusCode)
            {
                var reason=await documentRes.Content.ReadAsStringAsync();
                return Results.Json(Error("Não foi possível gerar o Word para envio.",reason[..Math.Min(reason.Length,500)]),
                    statusCode:documentRes.StatusCode==System.Net.HttpStatusCode.Conflict?409:502);
            }
            bytes=await documentRes.Content.ReadAsByteArrayAsync();
            fileName=documentRes.Headers.TryGetValues("X-SGQ-File-Name",out var names)
                ? Uri.UnescapeDataString(names.FirstOrDefault()??"")
                : $"Inspecao-{id}.docx";
        }
        if(bytes.Length<100 || bytes[0]!=0x50 || bytes[1]!=0x4B)
            return Results.Json(Error("Documento Word inválido."),statusCode:502);
        if(string.IsNullOrWhiteSpace(fileName)||!fileName.EndsWith(".docx",StringComparison.OrdinalIgnoreCase))
            fileName=$"Inspecao-{id}.docx";
        var project=ins.Value.GetProperty("grupos_inspecao").GetProperty("processos");
        string? Field(JsonElement row,string key)=>row.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String?v.GetString():null;
        var fst=Field(project,"codigo")??"SEM-FST";
        var customer=Field(project,"cliente")??"Cliente";
        var idempotency=System.Security.Cryptography.SHA256.HashData(bytes);
        var exportKey=Convert.ToHexString(idempotency).ToLowerInvariant();
        using var send=new HttpRequestMessage(HttpMethod.Post,hookUri);
        send.Headers.TryAddWithoutValidation("X-SGQ-Event-ID",exportKey);
        send.Content=JsonContent.Create(new {
            eventId=exportKey, origem="sgq",tipoDocumento="relatorio_inspecao",
            inspecaoId=id,laudoId=(string?)null,numeroFst=fst,cliente=customer,
            filename=fileName, contentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            contentBase64=Convert.ToBase64String(bytes),pastaAno=DateTime.UtcNow.Year.ToString()
        });
        using var sent=await client.SendAsync(send);
        var raw=await sent.Content.ReadAsStringAsync();
        var successful=sent.IsSuccessStatusCode;
        string? documentUrl=null;
        if(successful && raw.TrimStart().StartsWith("{"))
        {
            try { using var json=JsonDocument.Parse(raw);documentUrl=Field(json.RootElement,"webUrl")??Field(json.RootElement,"url"); } catch { }
        }
        var confirmed=successful&&!string.IsNullOrWhiteSpace(documentUrl);
        await RestAsync(client,token,HttpMethod.Post,"sgq_documento_integracoes","",
            new {inspecao_id=id,laudo_id=(string?)null,storage_path=(string?)null,
                destino="power_automate_sharepoint",status=confirmed?"enviado":successful?"pendente":"erro",
                documento_url=documentUrl,erro=successful?null:$"HTTP {(int)sent.StatusCode}: {raw[..Math.Min(raw.Length,200)]}",
                tentativas=1,solicitado_por=userId,enviado_em=confirmed?DateTimeOffset.UtcNow:(DateTimeOffset?)null},
            "return=minimal");
        if(!successful) return Results.Json(Error("Power Automate recusou o documento. Verifique o histórico do fluxo."),statusCode:502);
        return Results.Ok(new {data=new {enviado=confirmed,aceito=true,nome=fileName,webUrl=documentUrl,eventId=exportKey},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível enviar o Word ao Power Automate.",e.Message),statusCode:500);}
});

app.MapPost("/api/inspecoes/{id}/retencao", async (string id,RetentionRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);

        var insRows=await RestAsync(client,token,HttpMethod.Get,"inspecoes",
            $"select=id,numero,grupo_inspecao_id&excluido_em=is.null&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (ins,found)=FirstRow(insRows);
        if(!found) return Results.Json(Error("Inspeção não encontrada."),statusCode:404);

        // A retenção não integra os requisitos de conclusão da inspeção ou do
        // laudo. Registrar a decisão "não reter" é opcional; justificativa idem.
        if(input.Itens is null || input.Itens.Count==0)
        {
            var note=string.IsNullOrWhiteSpace(input.MotivoSemRetencao)
                ?null:input.MotivoSemRetencao.Trim();
            var updated=await RestAsync(client,token,HttpMethod.Patch,"inspecoes",
                $"select=id&id=eq.{Uri.EscapeDataString(id)}",
                new {retencao_decisao=false,retencao_motivo=note},"return=representation");
            if(!FirstRow(updated).found)
                return Results.Json(Error("Não foi possível registrar a decisão de não reter."),statusCode:409);
            return Results.Ok(new {data=new {retidos=0},error=(object?)null});
        }

        var groupId=ins!.Value.GetProperty("grupo_inspecao_id").GetString()!;
        var groupRows=await RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
            $"select=processo_id&id=eq.{Uri.EscapeDataString(groupId)}&limit=1");
        var (group,gfound)=FirstRow(groupRows);
        if(!gfound) throw new InvalidOperationException("Grupo da inspeção não encontrado.");
        var processId=group!.Value.GetProperty("processo_id").GetString()!;

        var reportRows=await RestAsync(client,token,HttpMethod.Get,"laudos",
            $"select=id,numero,storage_path&inspecao_id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (report,reportFound)=FirstRow(reportRows);
        string reportId;
        if(reportFound) reportId=report!.Value.GetProperty("id").GetString()!;
        else
        {
            var createdReport=await RestAsync(client,token,HttpMethod.Post,"laudos","select=id",
                new {inspecao_id=id,numero=ins.Value.GetProperty("numero").GetString()},"return=representation");
            var (rr,rf)=FirstRow(createdReport);
            if(!rf) throw new InvalidOperationException("Falha ao vincular laudo.");
            reportId=rr!.Value.GetProperty("id").GetString()!;
        }

        var retained=0;
        foreach(var item in input.Itens)
        {
            if(item.Quantidade<=0 || string.IsNullOrWhiteSpace(item.Endereco))
                return Results.Json(Error("Quantidade e endereço são obrigatórios para retenção."),statusCode:400);
            var processItemRows=await RestAsync(client,token,HttpMethod.Get,"processo_itens",
                $"select=id,produto_id,lote&processo_id=eq.{Uri.EscapeDataString(processId)}&id=eq.{Uri.EscapeDataString(item.ProcessoItemId)}&limit=1");
            var (processItem,pif)=FirstRow(processItemRows);
            if(!pif) return Results.Json(Error("Produto da inspeção não encontrado."),statusCode:404);
            var productId=processItem!.Value.GetProperty("produto_id").GetString()!;

            var alreadyRows=await RestAsync(client,token,HttpMethod.Get,"amostras",
                $"select=id&inspecao_id=eq.{Uri.EscapeDataString(id)}&produto_id=eq.{Uri.EscapeDataString(productId)}&limit=1");
            var (_,already)=FirstRow(alreadyRows);
            if(already) continue;

            var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
                $"select=sku,nome,foto_principal_path&id=eq.{Uri.EscapeDataString(productId)}&limit=1");
            var (product,pf)=FirstRow(productRows);
            var productSku=pf?StockText(product!.Value,"sku"):null;
            if(string.IsNullOrWhiteSpace(productSku))
                return Results.Json(Error("SKU ausente no estoque. Vincule o produto Omie antes de reter."),statusCode:409);
            var omie=await OmieStockProduct(client,token,productSku);
            if(!omie.Found)return Results.Json(Error(omie.Error),statusCode:422);
            // Nomes compartilhados não provam duplicidade: o Omie confirma o SKU
            // individualmente. Nunca reatribuir outra posição nem alterar movimentos.
            var conflict=await StockDuplicateDescription(client,token,productSku,omie.Name!);
            if(conflict!=null)app.Logger.LogInformation(
                "Retenção SKU {Sku} validado no Omie com descrição compartilhada por {OtherSku}",productSku,conflict);
            var productName=omie.Name;
            var principalPhoto=pf && product!.Value.TryGetProperty("foto_principal_path",out var pp)&&pp.ValueKind==JsonValueKind.String?pp.GetString():null;
            var retentionPhoto=string.IsNullOrWhiteSpace(item.FotoCadastroPath)?principalPhoto:item.FotoCadastroPath;
            var lote=processItem.Value.TryGetProperty("lote",out var lt)&&lt.ValueKind==JsonValueKind.String?lt.GetString():null;
            var code=$"AMO-{DateTime.UtcNow.Year}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

            var createdSample=await RestAsync(client,token,HttpMethod.Post,"amostras","select=id",
                new {
                    codigo=code,
                    inspecao_id=id,
                    produto_id=productId,
                    processo_id=processId,
                    grupo_inspecao_id=groupId,
                    lote,
                    quantidade_inicial=item.Quantidade,
                    status="ativa",
                    endereco=item.Endereco.Trim(),
                    unidade_controle="unidade",
                    descricao=productName,
                    laudo_id=reportId,
                    foto_cadastro_path=retentionPhoto
                },"return=representation");
            var (sample,sf)=FirstRow(createdSample);
            if(!sf) throw new InvalidOperationException("Falha ao criar amostra retida.");
            var sampleId=sample!.Value.GetProperty("id").GetString()!;

            await RestAsync(client,token,HttpMethod.Post,"amostra_movimentacoes","",
                new {
                    amostra_id=sampleId,
                    tipo="entrada",
                    quantidade=item.Quantidade,
                    endereco_destino=item.Endereco.Trim(),
                    motivo="Retenção após finalização da inspeção",
                    usuario_id=userId
                },"return=minimal");
            retained++;
        }

        await RestAsync(client,token,HttpMethod.Patch,"inspecoes",$"id=eq.{Uri.EscapeDataString(id)}",
            new {retencao_decisao=true,retencao_motivo=(string?)null},"return=minimal");

        return Results.Ok(new {data=new {retidos=retained,laudo_id=reportId},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao registrar retenção.",e.Message),statusCode:500);}
});

app.MapGet("/api/amostras/{id}/detalhe", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var rows=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",
            $"select=id,foto_cadastro_path,produto_foto_principal_path,laudo_id,laudo_numero,laudo_storage_path&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (sample,found)=FirstRow(rows);
        if(!found) return Results.Json(Error("Amostra não encontrada."),statusCode:404);

        async Task<string?> Sign(string bucket,string? path)
        {
            if(string.IsNullOrWhiteSpace(path)) return null;
            var msg=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/storage/v1/object/sign/{Uri.EscapeDataString(bucket)}/{EncodedPath(path)}");
            ApplyAuth(msg,token);
            msg.Content=JsonContent.Create(new {expiresIn=3600});
            var res=await client.SendAsync(msg);
            if(!res.IsSuccessStatusCode) return null;
            var raw=await res.Content.ReadAsStringAsync();
            using var doc=JsonDocument.Parse(raw);
            var root=doc.RootElement;
            var url=root.TryGetProperty("signedURL",out var s1)?s1.GetString():
                root.TryGetProperty("signedUrl",out var s2)?s2.GetString():null;
            if(!string.IsNullOrWhiteSpace(url)&&url.StartsWith("/")) url=supabaseUrl+"/storage/v1"+url;
            return url;
        }

        string? Value(string name)=>sample!.Value.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
        var cadastro=await Sign("amostra-cadastro",Value("foto_cadastro_path"));
        var principal=await Sign("produto-fotos",Value("produto_foto_principal_path"));
        var report=await Sign("laudos",Value("laudo_storage_path"));
        return Results.Ok(new {data=new {
            fotoCadastroUrl=cadastro,
            produtoFotoPrincipalUrl=principal,
            laudo=string.IsNullOrWhiteSpace(Value("laudo_id"))?null:new {numero=Value("laudo_numero"),url=report}
        },error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar amostra.",e.Message),statusCode:500);}
});

// Stock SKU identity is the code validated by Omie, never the free-text description.
async Task<(bool Found,string? Name,string Error)> OmieStockProduct(
    HttpClient client,string token,string code)
{
    if(string.IsNullOrWhiteSpace(code))return (false,null,"SKU obrigatório.");
    using var fn=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/omie-produto");
    ApplyAuth(fn,token);
    fn.Content=JsonContent.Create(new {codigo=code.Trim()});
    try{
        using var res=await client.SendAsync(fn);
        if(!res.IsSuccessStatusCode)return (false,null,"Não foi possível validar o SKU no Omie.");
        using var doc=JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root=doc.RootElement;
        var found=root.TryGetProperty("found",out var status)&&status.ValueKind==JsonValueKind.True;
        var name=root.TryGetProperty("descricao",out var d)&&d.ValueKind==JsonValueKind.String?d.GetString():null;
        return found&&!string.IsNullOrWhiteSpace(name)
            ?(true,name!.Trim(),""):(false,null,"SKU não localizado ou sem descrição no Omie.");
    }catch{return (false,null,"Integração Omie indisponível; cadastro bloqueado até validação.");}
}
async Task<string?> StockDuplicateDescription(HttpClient client,string token,string sku,string name)
{
    var results=await RestAsync(client,token,HttpMethod.Get,"produtos",
        $"select=sku,nome&nome=ilike.{Uri.EscapeDataString(name)}&limit=500");
    if(results is not {ValueKind:JsonValueKind.Array})return null;
    foreach(var product in results.Value.EnumerateArray()){
        var other=StockText(product,"sku");
        var otherName=StockText(product,"nome");
        if(!string.IsNullOrWhiteSpace(other)&&
           !string.Equals(other,sku,StringComparison.OrdinalIgnoreCase)&&
           string.Equals(otherName?.Trim(),name.Trim(),StringComparison.OrdinalIgnoreCase))
            return other;
    }
    return null;
}
app.MapGet("/api/estoque/conflitos-sku",async(HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var rows=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",
            "select=id,codigo,sku,descricao,produto_id,saldo,endereco,processo_referencia&status=eq.ativa&limit=4000");
        var issues=new List<object>();
        if(rows is {ValueKind:JsonValueKind.Array}){
            foreach(var group in rows.Value.EnumerateArray()
                .Where(x=>!string.IsNullOrWhiteSpace(StockText(x,"sku"))&&
                          !string.IsNullOrWhiteSpace(StockText(x,"descricao")))
                .GroupBy(x=>StockText(x,"descricao")!.Trim().ToUpperInvariant())){
                var codes=group.Select(x=>StockText(x,"sku")!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
                if(codes.Length>1)
                    issues.Add(new{
                        descricao=StockText(group.First(),"descricao"),skus=codes,registros=group.Count(),
                        posicoes=group.Select(p=>new {
                            id=StockText(p,"id"),codigo=StockText(p,"codigo"),
                            sku=StockText(p,"sku"),descricao=StockText(p,"descricao"),
                            endereco=StockText(p,"endereco"),processo=StockText(p,"processo_referencia"),
                            saldo=p.TryGetProperty("saldo",out var stock)&&stock.ValueKind==JsonValueKind.Number?stock.GetDecimal():0m
                        }).OrderBy(p=>p.codigo).ToArray()
                    });
            }
        }
        return Results.Ok(new {data=new {conflitos=issues},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao verificar SKUs de estoque.",e.Message),statusCode:500);}
});
app.MapPost("/api/estoque/validar-sku",async(ProductLookupRequest input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var token=Token(request);var client=factory.CreateClient("supabase");
        await CurrentUserId(client,token);
        var sku=(input.Codigo??"").Trim();
        var result=await OmieStockProduct(client,token,sku);
        if(!result.Found)return Results.Json(Error(result.Error),statusCode:422);
        var other=await StockDuplicateDescription(client,token,sku,result.Name!);
        return Results.Ok(new{data=new{sku,descricao=result.Name,found=true,
            conflito=other==null?null:other},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao validar SKU no Omie.",e.Message),statusCode:502);}
});

// Resolve ambiguous labels one physical stock record at a time; never merge products or rewrite stock movements.
app.MapPost("/api/estoque/corrigir-sku",async(CorrectSampleSkuRequest input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(input.AmostraId,out _)||string.IsNullOrWhiteSpace(input.SkuCorreto)||
           string.IsNullOrWhiteSpace(input.SkuAnterior))
            return Results.Json(Error("Selecione uma posição de estoque e o SKU correto."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        if(!await InventoryAuthorized(client,token))
            return Results.Json(Error("Perfil sem permissão para corrigir SKUs do estoque."),statusCode:403);
        var rows=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",
            $"select=id,codigo,sku,descricao,produto_id,saldo&id=eq.{Uri.EscapeDataString(input.AmostraId)}&status=eq.ativa&limit=1");
        var (current,found)=FirstRow(rows);
        if(!found)return Results.Json(Error("Posição de estoque não localizada ou inativa."),statusCode:404);
        var oldSku=StockText(current!.Value,"sku")??"";
        if(!string.Equals(oldSku,input.SkuAnterior.Trim(),StringComparison.OrdinalIgnoreCase))
            return Results.Json(Error("A identificação desta amostra mudou. Atualize a tela e confira novamente."),statusCode:409);
        var correct=input.SkuCorreto.Trim();
        var omie=await OmieStockProduct(client,token,correct);
        if(!omie.Found)return Results.Json(Error(omie.Error),statusCode:422);
        var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
            $"select=id,sku,nome&sku=ilike.{Uri.EscapeDataString(correct)}&limit=1");
        var (product,exists)=FirstRow(productRows);
        string productId;
        if(exists)productId=product!.Value.GetProperty("id").GetString()!;
        else{
            var added=await RestAsync(client,token,HttpMethod.Post,"produtos","select=id",
                new {sku=correct,nome=omie.Name},"return=representation");
            var (created,success)=FirstRow(added);
            if(!success)throw new InvalidOperationException("Não foi possível registrar o SKU validado no Omie.");
            productId=created!.Value.GetProperty("id").GetString()!;
        }
        var oldProductId=StockText(current.Value,"produto_id");
        var oldDescription=StockText(current.Value,"descricao");
        if(string.Equals(oldSku,correct,StringComparison.OrdinalIgnoreCase)&&
           string.Equals(oldDescription?.Trim(),omie.Name?.Trim(),StringComparison.Ordinal))
            return Results.Ok(new{data=new{ok=true,alterado=false,sku=correct,descricao=omie.Name},error=(object?)null});

        var expectedProduct=string.IsNullOrWhiteSpace(oldProductId)?"produto_id=is.null":
            $"produto_id=eq.{Uri.EscapeDataString(oldProductId)}";
        var updated=await RestAsync(client,token,HttpMethod.Patch,"amostras",
            $"select=id&id=eq.{Uri.EscapeDataString(input.AmostraId)}&status=eq.ativa&{expectedProduct}",
            new {produto_id=productId,descricao=omie.Name},"return=representation");
        if(!FirstRow(updated).found)
            return Results.Json(Error("A posição foi alterada por outro usuário. Atualize a tela antes de corrigir."),statusCode:409);
        // Record the precise before/after identity; quantities and movements remain untouched.
        try{
            await RestAsync(client,token,HttpMethod.Post,"audit_log","",
                new {usuario_id=userId,entidade="amostras",entidade_id=input.AmostraId,
                    acao="correcao_sku_omie",dados=new {
                        sku_anterior=oldSku,descricao_anterior=oldDescription,produto_id_anterior=oldProductId,
                        sku_novo=correct,descricao_nova=omie.Name,produto_id_novo=productId,
                        motivo=string.IsNullOrWhiteSpace(input.Motivo)?"Identificação conferida no Omie":input.Motivo.Trim(),
                        registrado_em=DateTimeOffset.UtcNow
                    }},"return=minimal");
        }catch(Exception logError){
            app.Logger.LogError(logError,"Falha ao registrar auditoria da correção SKU {AmostraId}",input.AmostraId);
            return Results.Ok(new{data=new{ok=true,alterado=true,auditoriaPendente=true,sku=correct,descricao=omie.Name},error=(object?)null});
        }
        return Results.Ok(new{data=new{ok=true,alterado=true,sku=correct,descricao=omie.Name},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao corrigir SKU desta posição de estoque.",e.Message),statusCode:500);}
});

app.MapPost("/api/amostras/criar", async (CreateSampleRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        if(string.IsNullOrWhiteSpace(input.GroupId)||input.Quantidade<=0||string.IsNullOrWhiteSpace(input.Endereco))
            return Results.Json(Error("Selecione a inspeção e informe quantidade e endereço."),statusCode:400);

        var groupRows=await RestAsync(client,token,HttpMethod.Get,"grupos_inspecao",
            $"select=id,nome,processo_id&id=eq.{Uri.EscapeDataString(input.GroupId)}&limit=1");
        var (group,found)=FirstRow(groupRows);
        if(!found) return Results.Json(Error("Grupo de inspeção não encontrado."),statusCode:404);
        var sku=(input.Sku??"").Trim();
        var omie=await OmieStockProduct(client,token,sku);
        if(!omie.Found)return Results.Json(Error(omie.Error),statusCode:422);
        // Descrição semelhante não identifica duplicidade. O código e a descrição
        // são conferidos no Omie; versões e produtos diferentes podem compartilhar
        // um título abreviado no SGQ. A reconciliação é feita por posição de estoque.
        var conflict=await StockDuplicateDescription(client,token,sku,omie.Name!);
        if(conflict!=null)app.Logger.LogInformation(
            "SKU {Sku} comparte descrição com {OtherSku}; ambos requerem identificação individual no estoque",sku,conflict);
        var productRows=await RestAsync(client,token,HttpMethod.Get,"produtos",
            $"select=id&sku=ilike.{Uri.EscapeDataString(sku)}&limit=1");
        var (product,pf)=FirstRow(productRows);
        string productId;
        if(pf)productId=product!.Value.GetProperty("id").GetString()!;
        else{
            var createdProduct=await RestAsync(client,token,HttpMethod.Post,"produtos","select=id",
                new {sku,nome=omie.Name},"return=representation");
            var (cp,cf)=FirstRow(createdProduct);
            if(!cf)return Results.Json(Error("Não foi possível vincular o produto Omie."),statusCode:500);
            productId=cp!.Value.GetProperty("id").GetString()!;
        }
        var code=$"AMO-{DateTime.UtcNow.Year}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var description=omie.Name;

        var created=await RestAsync(client,token,HttpMethod.Post,"amostras","select=id",
            new {
                codigo=code,
                processo_id=group!.Value.GetProperty("processo_id").GetString(),
                grupo_inspecao_id=input.GroupId,
                produto_id=productId,
                descricao=description,
                lote=string.IsNullOrWhiteSpace(input.Lote)?null:input.Lote.Trim(),
                quantidade_inicial=input.Quantidade,
                unidade_controle=string.IsNullOrWhiteSpace(input.Unidade)?"conjunto":input.Unidade,
                endereco=input.Endereco.Trim(),
                status="ativa"
            },"return=representation");
        var (sample,sf)=FirstRow(created);
        if(!sf) throw new InvalidOperationException("Falha ao criar amostra.");
        var sampleId=sample!.Value.GetProperty("id").GetString()!;

        await RestAsync(client,token,HttpMethod.Post,"amostra_movimentacoes","",
            new {
                amostra_id=sampleId,
                tipo="entrada",
                quantidade=input.Quantidade,
                endereco_destino=input.Endereco.Trim(),
                motivo="Retenção após inspeção",
                usuario_id=userId
            },"return=minimal");
        return Results.Ok(new {data=new {id=sampleId,codigo=code},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao criar amostra.",e.Message),statusCode:500);}
});


async Task<bool> InventoryAuthorized(HttpClient client,string token,bool approval=false)
{
    var userId=await CurrentUserId(client,token);
    var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",
        $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
    var (profile,found)=FirstRow(profiles);
    var role=found&&profile!.Value.TryGetProperty("perfil",out var r)?r.GetString():"";
    return approval?role is "administrador" or "gestor":
        role is "administrador" or "gestor" or "inspetor";
}
string? StockText(JsonElement row,string field)=>
    row.TryGetProperty(field,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
decimal StockNumber(JsonElement row,string field)=>
    row.TryGetProperty(field,out var value)&&value.ValueKind==JsonValueKind.Number?value.GetDecimal():0m;

app.MapGet("/api/estoque/inventarios",async(HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var client=factory.CreateClient("supabase");var token=Token(request);
        await CurrentUserId(client,token);
        var items=await RestAsync(client,token,HttpMethod.Get,"inventarios",
            "select=id,codigo,status,endereco,observacao,criado_em,concluido_em,ajustado_em&order=criado_em.desc&limit=50");
        return Results.Ok(new {data=new {inventarios=items},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao listar inventários.",e.Message),statusCode:500);}
});
app.MapPost("/api/estoque/inventarios",async(CreateInventoryRequest input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        var client=factory.CreateClient("supabase");var token=Token(request);
        if(!await InventoryAuthorized(client,token))
            return Results.Json(Error("Sem permissão para iniciar inventários."),statusCode:403);
        var endereco=string.IsNullOrWhiteSpace(input.Endereco)?null:input.Endereco.Trim();
        var query="select=id,sku,descricao,endereco,saldo,unidade_controle&status=eq.ativa&saldo=gt.0&limit=4000";
        if(endereco!=null)query+="&endereco=eq."+Uri.EscapeDataString(endereco);
        var snapshots=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",query);
        if(snapshots is not {ValueKind:JsonValueKind.Array} || snapshots.Value.GetArrayLength()==0)
            return Results.Json(Error("Não há amostras com saldo para este inventário."),statusCode:400);
        if(snapshots.Value.GetArrayLength()>=4000)
            return Results.Json(Error("Inventário acima do limite por sessão; filtre por endereço."),statusCode:400);
        var userId=await CurrentUserId(client,token);
        var codigo=$"INV-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var newRow=await RestAsync(client,token,HttpMethod.Post,"inventarios","select=id,codigo",
            new {codigo,status="aberto",endereco,criado_por=userId},"return=representation");
        var (session,created)=FirstRow(newRow);
        if(!created)return Results.Json(Error("Não foi possível abrir o inventário."),statusCode:500);
        var invId=session!.Value.GetProperty("id").GetString()!;
        var records=snapshots.Value.EnumerateArray().Select(row=>new{
            inventario_id=invId,amostra_id=row.GetProperty("id").GetString(),
            sku=StockText(row,"sku"),descricao=StockText(row,"descricao"),
            endereco=StockText(row,"endereco"),
            unidade_controle=StockText(row,"unidade_controle")??"unidade",
            saldo_sistema=StockNumber(row,"saldo")
        }).ToArray();
        await RestAsync(client,token,HttpMethod.Post,"inventario_itens","",records,"return=minimal");
        return Results.Ok(new {data=new {id=invId,codigo,itens=records.Length},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Não foi possível criar inventário.",e.Message),statusCode:500);}
});
// Cancels only an open inventory; retains count snapshots for audit and never posts stock movements.
app.MapPost("/api/estoque/inventarios/{id}/excluir",async(string id,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inventário inválido."),statusCode:400);
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!await InventoryAuthorized(client,token,approval:true))
            return Results.Json(Error("Somente gestores e administradores podem excluir inventários."),statusCode:403);
        var userId=await CurrentUserId(client,token);
        var rows=await RestAsync(client,token,HttpMethod.Get,"inventarios",
            $"select=id,codigo,status,observacao&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inv,found)=FirstRow(rows);
        if(!found)return Results.Json(Error("Inventário não encontrado."),statusCode:404);
        if(StockText(inv!.Value,"status")!="aberto")
            return Results.Json(Error("Somente inventários iniciados e ainda abertos podem ser excluídos."),statusCode:409);
        var previous=StockText(inv.Value,"observacao");
        var audit=$"[Excluído em {DateTimeOffset.UtcNow:O} por {userId}]";
        var observation=string.IsNullOrWhiteSpace(previous)?audit:previous+"\n"+audit;
        var updated=await RestAsync(client,token,HttpMethod.Patch,"inventarios",
            $"id=eq.{Uri.EscapeDataString(id)}&status=eq.aberto&select=id",
            new {status="cancelado",observacao=observation},"return=representation");
        var (_,saved)=FirstRow(updated);
        if(!saved)return Results.Json(Error("Inventário já foi concluído ou excluído."),statusCode:409);
        return Results.Ok(new {data=new{ok=true},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao excluir inventário.",e.Message),statusCode:500);}
});
app.MapGet("/api/estoque/inventarios/{id}",async(string id,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inventário inválido."),statusCode:400);
        var client=factory.CreateClient("supabase");var token=Token(request);
        await CurrentUserId(client,token);
        var list=await RestAsync(client,token,HttpMethod.Get,"inventarios",
            $"select=*&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inv,found)=FirstRow(list);
        if(!found)return Results.Json(Error("Inventário não encontrado."),statusCode:404);
        var items=await RestAsync(client,token,HttpMethod.Get,"inventario_itens",
            $"select=id,inventario_id,amostra_id,sku,descricao,endereco,unidade_controle,saldo_sistema,quantidade_contada,contado_em&inventario_id=eq.{Uri.EscapeDataString(id)}&order=sku.asc&limit=4000");
        return Results.Ok(new {data=new {inventario=inv,itens=items},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao carregar inventário.",e.Message),statusCode:500);}
});
app.MapPut("/api/estoque/inventarios/{id}/contar",async(string id,CountInventoryRequest input,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _)||!Guid.TryParse(input.AmostraId,out _))
            return Results.Json(Error("Identificador inválido."),statusCode:400);
        if(input.Quantidade.HasValue&&input.Quantidade.Value<0)
            return Results.Json(Error("A contagem não pode ser negativa."),statusCode:400);
        var client=factory.CreateClient("supabase");var token=Token(request);
        if(!await InventoryAuthorized(client,token))
            return Results.Json(Error("Sem permissão para realizar contagem."),statusCode:403);
        var invRows=await RestAsync(client,token,HttpMethod.Get,"inventarios",
            $"select=status&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (inv,found)=FirstRow(invRows);
        if(!found||StockText(inv!.Value,"status")!="aberto")
            return Results.Json(Error("Este inventário não está aberto."),statusCode:409);
        var updated=await RestAsync(client,token,HttpMethod.Patch,"inventario_itens",
            $"inventario_id=eq.{Uri.EscapeDataString(id)}&amostra_id=eq.{Uri.EscapeDataString(input.AmostraId)}&select=id",
            new {quantidade_contada=input.Quantidade,
                contado_por=input.Quantidade.HasValue?await CurrentUserId(client,token):null,
                contado_em=input.Quantidade.HasValue?DateTimeOffset.UtcNow:(DateTimeOffset?)null},
            "return=representation");
        var (_,saved)=FirstRow(updated);
        if(!saved)return Results.Json(Error("Item não encontrado no inventário."),statusCode:404);
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao salvar contagem.",e.Message),statusCode:500);}
});
app.MapPost("/api/estoque/inventarios/{id}/fechar",async(string id,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inventário inválido."),statusCode:400);
        var client=factory.CreateClient("supabase");var token=Token(request);
        if(!await InventoryAuthorized(client,token,approval:true))
            return Results.Json(Error("Somente gestores e administradores podem fechar inventários."),statusCode:403);
        var rows=await RestAsync(client,token,HttpMethod.Get,"inventario_itens",
            $"select=saldo_sistema,quantidade_contada&inventario_id=eq.{Uri.EscapeDataString(id)}&limit=4000");
        if(rows is not {ValueKind:JsonValueKind.Array}||rows.Value.GetArrayLength()==0)
            return Results.Json(Error("Inventário sem itens."),statusCode:400);
        if(rows.Value.EnumerateArray().Any(x=>!x.TryGetProperty("quantidade_contada",out var n)||n.ValueKind==JsonValueKind.Null))
            return Results.Json(Error("Existem itens sem contagem. Informe inclusive o valor zero."),statusCode:409);
        var divergencias=rows.Value.EnumerateArray().Count(x=>
            StockNumber(x,"quantidade_contada")!=StockNumber(x,"saldo_sistema"));
        var changed=await RestAsync(client,token,HttpMethod.Patch,"inventarios",
            $"id=eq.{Uri.EscapeDataString(id)}&status=eq.aberto&select=id",
            new {status="fechado",concluido_em=DateTimeOffset.UtcNow},"return=representation");
        var (_,saved)=FirstRow(changed);
        if(!saved)return Results.Json(Error("O inventário já foi fechado ou alterado."),statusCode:409);
        return Results.Ok(new {data=new {ok=true,divergencias},error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao fechar inventário.",e.Message),statusCode:500);}
});
app.MapPost("/api/estoque/inventarios/{id}/aplicar",async(string id,HttpRequest request,IHttpClientFactory factory)=>{
    try{
        if(!Guid.TryParse(id,out _))return Results.Json(Error("Inventário inválido."),statusCode:400);
        var client=factory.CreateClient("supabase");var token=Token(request);
        if(!await InventoryAuthorized(client,token,approval:true))
            return Results.Json(Error("Somente gestores e administradores podem aprovar ajustes."),statusCode:403);
        var applied=await RestAsync(client,token,HttpMethod.Post,"rpc/sgq_aplicar_inventario","",
            new {p_inventario_id=id},"return=representation");
        return Results.Ok(new {data=applied,error=(object?)null});
    }catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao aplicar inventário. O saldo pode ter mudado; revise a contagem.",e.Message),statusCode:409);}
});

app.MapPost("/api/estoque/{sampleId}/movimentar", async (string sampleId,StockMoveRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        if(input.Quantidade<=0) return Results.Json(Error("Informe uma quantidade válida."),statusCode:400);
        var allowed=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"retirada","descarte","transferencia","devolucao","entrada"};
        if(!allowed.Contains(input.Tipo)) return Results.Json(Error("Tipo de movimentação inválido."),statusCode:400);

        var rows=await RestAsync(client,token,HttpMethod.Get,"vw_saldo_amostras",
            $"select=id,saldo,endereco&id=eq.{Uri.EscapeDataString(sampleId)}&limit=1");
        var (sample,found)=FirstRow(rows);
        if(!found) return Results.Json(Error("Amostra não encontrada."),statusCode:404);
        var saldo=sample!.Value.TryGetProperty("saldo",out var sl)&&sl.ValueKind==JsonValueKind.Number?sl.GetDecimal():0m;
        var origin=sample.Value.TryGetProperty("endereco",out var ed)&&ed.ValueKind==JsonValueKind.String?ed.GetString():null;
        if((input.Tipo=="retirada"||input.Tipo=="descarte")&&input.Quantidade>saldo)
            return Results.Json(Error("Quantidade maior que o saldo disponível."),statusCode:400);

        var dest=string.IsNullOrWhiteSpace(input.Endereco)?origin:input.Endereco.Trim();
        await RestAsync(client,token,HttpMethod.Post,"amostra_movimentacoes","",
            new {
                amostra_id=sampleId,
                tipo=input.Tipo,
                quantidade=input.Quantidade,
                endereco_origem=origin,
                endereco_destino=(input.Tipo=="transferencia"||input.Tipo=="devolucao")?dest:null,
                motivo=string.IsNullOrWhiteSpace(input.Motivo)?null:input.Motivo.Trim(),
                usuario_id=userId
            },"return=minimal");
        if(input.Tipo=="transferencia"&&!string.IsNullOrWhiteSpace(dest))
            await RestAsync(client,token,HttpMethod.Patch,"amostras",$"id=eq.{Uri.EscapeDataString(sampleId)}",new {endereco=dest},"return=minimal");

        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao movimentar estoque.",e.Message),statusCode:500);}
});

app.MapPost("/api/its/cadastrar", async (RegisterItRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(string.IsNullOrWhiteSpace(input.Codigo)||string.IsNullOrWhiteSpace(input.Titulo)||string.IsNullOrWhiteSpace(input.Versao)||string.IsNullOrWhiteSpace(input.ArquivoStoragePath))
            return Results.Json(Error("Código, título, versão e arquivo são obrigatórios."),statusCode:400);

        if(input.SomenteRascunho)
        {
            var userId=await CurrentUserId(client,token);
            var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",$"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
            var (profile,authorized)=FirstRow(profiles);
            if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor"))
                return Results.Json(Error("Somente administrador ou gestor pode cadastrar modelos de IT."),statusCode:403);
            if(!input.ArquivoStoragePath.StartsWith("modelos-v2/"+userId+"/",StringComparison.Ordinal)||
                !Regex.IsMatch(input.ArquivoStoragePath,@"^modelos-v2/[0-9a-f-]{36}/[0-9a-f-]{36}\.docx$",RegexOptions.IgnoreCase))
                return Results.Json(Error("Caminho do modelo inválido."),statusCode:400);
            using var head=new HttpRequestMessage(HttpMethod.Get,$"{supabaseUrl}/storage/v1/object/authenticated/it-documentos/{EncodedPath(input.ArquivoStoragePath)}");
            ApplyAuth(head,token);
            using var stored=await client.SendAsync(head,HttpCompletionOption.ResponseHeadersRead);
            if(!stored.IsSuccessStatusCode)
                return Results.Json(Error("Arquivo Word privado não localizado ou não autorizado."),statusCode:409);
        }
        var itRows=await RestAsync(client,token,HttpMethod.Post,"instrucoes_trabalho","on_conflict=codigo&select=id",
            new {codigo=input.Codigo.Trim(),titulo=input.Titulo.Trim(),ativo=true},
            input.SomenteRascunho?"resolution=ignore-duplicates,return=representation":"resolution=merge-duplicates,return=representation");
        if(input.SomenteRascunho&&!FirstRow(itRows).Item2)
            itRows=await RestAsync(client,token,HttpMethod.Get,"instrucoes_trabalho",$"select=id&codigo=eq.{Uri.EscapeDataString(input.Codigo.Trim())}&limit=1");
        var (it,found)=FirstRow(itRows);
        if(!found) throw new InvalidOperationException("Falha ao cadastrar IT.");
        var itId=it!.Value.GetProperty("id").GetString()!;

        if(input.SomenteRascunho)
        {
            var versions=await RestAsync(client,token,HttpMethod.Get,"it_versoes",$"select=id,arquivo_storage_path,status&instrucao_trabalho_id=eq.{itId}&versao=eq.{Uri.EscapeDataString(input.Versao.Trim())}&limit=1");
            var (existing,alreadyExists)=FirstRow(versions);
            if(alreadyExists)
            {
                if(existing!.Value.GetProperty("arquivo_storage_path").GetString()==input.ArquivoStoragePath&&existing.Value.GetProperty("status").GetString()=="rascunho")
                    return Results.Ok(new {data=new {id=existing.Value.GetProperty("id").GetString(),status="rascunho"},error=(object?)null});
                return Results.Json(Error("Esta versão já existe. Informe outra versão para preservar o histórico."),statusCode:409);
            }
        }
        var versionRows=await RestAsync(client,token,HttpMethod.Post,"it_versoes","select=id",
            new {
                instrucao_trabalho_id=itId,
                versao=input.Versao.Trim(),
                vigencia=input.Vigencia,
                status="rascunho",
                arquivo_nome=input.ArquivoNome,
                arquivo_storage_path=input.ArquivoStoragePath,
                arquivo_mime=input.ArquivoMime,
                leitura_ia_status="aguardando"
            },"return=representation");
        var (version,vf)=FirstRow(versionRows);
        if(!vf) throw new InvalidOperationException("Falha ao criar versão da IT.");
        var versionId=version!.Value.GetProperty("id").GetString()!;

        if(input.SomenteRascunho)
            return Results.Ok(new {data=new {id=versionId,status="rascunho"},error=(object?)null});
        object? structure=null;
        string? structureError=null;
        try
        {
            var msg=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/estruturar-it");
            ApplyAuth(msg,token);
            msg.Content=JsonContent.Create(new {it_versao_id=versionId});
            var res=await client.SendAsync(msg);
            var raw=await res.Content.ReadAsStringAsync();
            if(res.IsSuccessStatusCode)
            {
                try{structure=JsonSerializer.Deserialize<JsonElement>(raw);}catch{structure=raw;}
            }
            else structureError=raw;
        }
        catch(Exception e){structureError=e.Message;}

        return Results.Ok(new {data=new {id=versionId,estrutura=structure,estrutura_erro=structureError},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao cadastrar IT.",e.Message),statusCode:500);}
});

app.MapPost("/api/its/{id}/publicar", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        if(!Guid.TryParse(id,out var versionId))
            return Results.Json(Error("Versão inválida."),statusCode:400);
        var userId=await CurrentUserId(client,token);
        var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",$"select=perfil&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,authorized)=FirstRow(profiles);
        if(!authorized||profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor"))
            return Results.Json(Error("A gestão de versões exige gestor ou administrador."),statusCode:403);
        if(!Guid.TryParse(request.Query["revisao"].ToString(),out var marker))
            return Results.Json(Error("Reabra a revisão antes de publicar."),statusCode:409);
        var published=await RestAsync(client,token,HttpMethod.Patch,"it_versoes",$"select=id&id=eq.{versionId}&status=eq.em_revisao&controle_revisao=eq.{marker}",
            new {status="publicada",confirmacao_revisao=marker,leitura_ia_status="publicada",revisado_por=userId,revisado_em=DateTimeOffset.UtcNow},"return=representation");
        if(!FirstRow(published).found)
            return Results.Json(Error("Versão alterada ou fora de revisão. Confira os critérios novamente."),statusCode:409);
        return Results.Ok(new {data=new {ok=true},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao publicar IT.",e.Message),statusCode:500);}
});


// Inventory photo recovery is independent from physical counting: a retry
// must never update quantidade_contada or create another counted item.
app.MapPost("/api/inventario/cego/itens/{itemId}/foto/registrar", async (
    string itemId, InventoryPhotoRegisterRequest input,HttpRequest request,IHttpClientFactory factory) =>
{
    try
    {
        if(!Guid.TryParse(itemId,out _))
            return Results.Json(Error("Item de inventário inválido."),statusCode:400);
        var path=(input.StoragePath??"").Trim();
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profiles=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,authorized)=FirstRow(profiles);
        if(!authorized || profile!.Value.GetProperty("perfil").GetString() is not ("administrador" or "gestor" or "inspetor"))
            return Results.Json(Error("Sem permissão para registrar fotos de inventário."),statusCode:403);
        var itemRows=await RestAsync(client,token,HttpMethod.Get,"sgq_inventario_cego_itens",
            $"select=id,inventario_id,codigo_omie,criado_por&id=eq.{Uri.EscapeDataString(itemId)}&limit=1");
        var (item,found)=FirstRow(itemRows);
        if(!found)return Results.Json(Error("Contagem não encontrada."),statusCode:404);
        var inventoryId=item!.Value.GetProperty("inventario_id").GetString()??"";
        var createdBy=item.Value.GetProperty("criado_por").GetString()??"";
        if(createdBy!=userId)
            return Results.Json(Error("A foto pertence à contagem de outro conferente."),statusCode:403);
        var parts=path.Split('/',StringSplitOptions.None);
        if(parts.Length!=4 || parts[0]!=userId || parts[1]!=inventoryId || parts[2]!=itemId ||
            !Regex.IsMatch(parts[3],@"^[0-9a-fA-F-]{36}\.(png|jpg)$",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase))
            return Results.Json(Error("Caminho da foto não corresponde ao usuário e à contagem."),statusCode:400);

        // An existing matching row is an idempotent success even if a network
        // response was lost or the inventory has meanwhile been closed.
        async Task<(string? Id,string? Status,string? Path)> ExistingPhoto()
        {
            var rows=await RestAsync(client,token,HttpMethod.Get,"sgq_inventario_cego_imagens",
                $"select=id,status,storage_path&item_id=eq.{Uri.EscapeDataString(itemId)}&limit=1");
            var (row,exists)=FirstRow(rows);
            return !exists?(null,null,null):(
                row!.Value.GetProperty("id").GetString(),
                row.Value.GetProperty("status").GetString(),
                row.Value.GetProperty("storage_path").GetString());
        }
        var previous=await ExistingPhoto();
        if(previous.Id is not null)
            return previous.Path==path
                ?Results.Ok(new{data=new{id=previous.Id,status=previous.Status,alreadyRegistered=true},error=(object?)null})
                :Results.Json(Error("Esta contagem já possui outra fotografia registrada. Não refaça a contagem."),statusCode:409);

        var inventories=await RestAsync(client,token,HttpMethod.Get,"sgq_inventarios_cegos",
            $"select=id,status&id=eq.{Uri.EscapeDataString(inventoryId)}&limit=1");
        var (inventory,validInventory)=FirstRow(inventories);
        if(!validInventory || inventory!.Value.GetProperty("status").GetString()!="aberto")
            return Results.Json(Error("O inventário foi encerrado. Revise a foto pendente antes de reenviar."),statusCode:409);

        using(var head=new HttpRequestMessage(HttpMethod.Head,
            $"{supabaseUrl}/storage/v1/object/authenticated/sgq-inventario-cego/{EncodedPath(path)}"))
        {
            ApplyAuth(head,token);
            using var response=await client.SendAsync(head,HttpCompletionOption.ResponseHeadersRead);
            var status=(int)response.StatusCode;
            if(status==401||status==403)return Results.Json(Error("Sem permissão para acessar a foto enviada."),statusCode:403);
            if(status==429||status>=500)return Results.Json(Error("Armazenamento temporariamente indisponível. A contagem foi preservada."),statusCode:503);
            if(!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is 0)
                return Results.Json(Error("Foto ainda não está disponível no armazenamento. A contagem foi preservada."),statusCode:409);
        }
        var productCode=item.Value.GetProperty("codigo_omie").GetString()??"";
        try
        {
            var registered=await RestAsync(client,token,HttpMethod.Post,"sgq_inventario_cego_imagens",
                "select=id,status",new{item_id=itemId,codigo_omie=productCode,
                    storage_path=path,criado_por=userId},"return=representation");
            var (photo,created)=FirstRow(registered);
            if(created)
                return Results.Ok(new{data=new{id=photo!.Value.GetProperty("id").GetString(),
                    status=photo.Value.GetProperty("status").GetString(),alreadyRegistered=false},
                    error=(object?)null});
        }
        catch(InvalidOperationException e) when(e.Message.Contains("HTTP 409",StringComparison.Ordinal))
        {
            // Concurrent retries may have won the unique (item_id) index.
            var concurrent=await ExistingPhoto();
            if(concurrent.Id is not null && concurrent.Path==path)
                return Results.Ok(new{data=new{id=concurrent.Id,status=concurrent.Status,alreadyRegistered=true},
                    error=(object?)null});
        }
        return Results.Json(Error("Não foi possível vincular a foto. Confira o registro existente."),statusCode:409);
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){app.Logger.LogWarning(e,"Inventory photo registration failure {ItemId}",itemId);
        return Results.Json(Error("Não foi possível confirmar a foto do inventário."),statusCode:503);}
});

app.MapPost("/api/storage/{bucket}/upload", async (string bucket, HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token = Token(request);
        var path = request.Query["path"].ToString();
        var upsert = request.Query["upsert"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path)) return Results.Json(Error("Path obrigatório."), statusCode: 400);
        var form = await request.ReadFormAsync();
        var file = form.Files.FirstOrDefault();
        if (file is null) return Results.Json(Error("Arquivo obrigatório."), statusCode: 400);

        await using var stream = file.OpenReadStream();
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);

        var msg = new HttpRequestMessage(HttpMethod.Post, $"{supabaseUrl}/storage/v1/object/{Uri.EscapeDataString(bucket)}/{EncodedPath(path)}");
        ApplyAuth(msg, token);
        msg.Headers.TryAddWithoutValidation("x-upsert", upsert ? "true" : "false");
        msg.Content = content;

        var res = await factory.CreateClient("supabase").SendAsync(msg);
        var raw = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) return Results.Json(Error("Falha ao enviar arquivo.", raw), statusCode: (int)res.StatusCode);
        object? data;
        try { data = JsonSerializer.Deserialize<JsonElement>(raw); } catch { data = raw; }
        return Results.Json(new { data, error = (object?)null });
    }
    catch (UnauthorizedAccessException e) { return Results.Json(Error(e.Message), statusCode: 401); }
});

app.MapPut("/api/auditorias/templates/{rqCode}", async (string rqCode,AuditTemplateRequest input,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        if(string.IsNullOrWhiteSpace(input.StoragePath)||string.IsNullOrWhiteSpace(input.ArquivoNome)||string.IsNullOrWhiteSpace(input.RqVersion))
            return Results.Json(Error("Arquivo, caminho e versão do modelo são obrigatórios."),statusCode:400);
        var client=factory.CreateClient("supabase");
        var userId=await CurrentUserId(client,token);
        var profileRows=await RestAsync(client,token,HttpMethod.Get,"profiles",
            $"select=perfil,ativo&id=eq.{Uri.EscapeDataString(userId)}&ativo=is.true&limit=1");
        var (profile,foundProfile)=FirstRow(profileRows);
        var role=foundProfile&&profile!.Value.TryGetProperty("perfil",out var p)?p.GetString():null;
        if(role is not ("administrador" or "gestor"))
            return Results.Json(Error("Somente administrador ou gestor pode atualizar modelos Word oficiais."),statusCode:403);
        var updated=await RestAsync(client,token,HttpMethod.Patch,"auditoria_templates",
            $"rq_code=eq.{Uri.EscapeDataString(rqCode)}&select=*",
            new {
                storage_path=input.StoragePath,
                arquivo_nome=input.ArquivoNome,
                rq_version=input.RqVersion,
                ativo=true,
                atualizado_em=DateTimeOffset.UtcNow
            },"return=representation");
        var (row,found)=FirstRow(updated);
        if(!found) throw new InvalidOperationException("Modelo de auditoria não encontrado.");
        return Results.Ok(new {data=row,error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao atualizar modelo oficial.",e.Message),statusCode:500);}
});

app.MapGet("/api/auditorias/{id}/documento", async (string id,HttpRequest request,IHttpClientFactory factory)=>
{
    try
    {
        var token=Token(request);
        var client=factory.CreateClient("supabase");
        var rows=await RestAsync(client,token,HttpMethod.Get,"auditoria_execucoes",
            $"select=documento_storage_path,documento_nome&id=eq.{Uri.EscapeDataString(id)}&limit=1");
        var (execution,found)=FirstRow(rows);
        if(!found) return Results.Json(Error("Auditoria não encontrada."),statusCode:404);
        var path=execution!.Value.TryGetProperty("documento_storage_path",out var dp)&&dp.ValueKind==JsonValueKind.String?dp.GetString():null;
        var name=execution.Value.TryGetProperty("documento_nome",out var dn)&&dn.ValueKind==JsonValueKind.String?dn.GetString():null;
        if(string.IsNullOrWhiteSpace(path)) return Results.Ok(new {data=(object?)null,error=(object?)null});

        var sign=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/storage/v1/object/sign/auditoria-relatorios/{EncodedPath(path)}");
        ApplyAuth(sign,token);
        sign.Content=JsonContent.Create(new {expiresIn=300});
        var res=await client.SendAsync(sign);
        var raw=await res.Content.ReadAsStringAsync();
        if(!res.IsSuccessStatusCode) return Results.Json(Error("Falha ao abrir Word armazenado.",raw),statusCode:(int)res.StatusCode);
        using var doc=JsonDocument.Parse(raw);
        var root=doc.RootElement;
        var url=root.TryGetProperty("signedURL",out var s1)?s1.GetString():
            root.TryGetProperty("signedUrl",out var s2)?s2.GetString():null;
        if(!string.IsNullOrWhiteSpace(url)&&url.StartsWith("/")) url=supabaseUrl+"/storage/v1"+url;
        return Results.Ok(new {data=new {url,filename=name,path},error=(object?)null});
    }
    catch(UnauthorizedAccessException e){return Results.Json(Error(e.Message),statusCode:401);}
    catch(Exception e){return Results.Json(Error("Falha ao obter documento da auditoria.",e.Message),statusCode:500);}
});

app.MapGet("/api/auditorias/generate/{executionId}", async (string executionId, HttpRequest request, IHttpClientFactory factory) =>
{
    try
    {
        var token = Token(request);
        var client=factory.CreateClient("supabase");
        var msg = new HttpRequestMessage(HttpMethod.Get, $"{auditDocsUrl}/generate/{Uri.EscapeDataString(executionId)}");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await client.SendAsync(msg);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        if (!res.IsSuccessStatusCode)
            return Results.Text(Encoding.UTF8.GetString(bytes), "application/json", statusCode: (int)res.StatusCode);

        var integrationStatus="not_configured";
        try
        {
            var integration=new HttpRequestMessage(HttpMethod.Post,$"{supabaseUrl}/functions/v1/sgq-auditoria-integracao");
            ApplyAuth(integration,token);
            integration.Content=JsonContent.Create(new {executionId});
            var intRes=await client.SendAsync(integration);
            var raw=await intRes.Content.ReadAsStringAsync();
            if(intRes.IsSuccessStatusCode)
            {
                using var doc=JsonDocument.Parse(raw);
                var root=doc.RootElement;
                var configured=root.TryGetProperty("configured",out var cf)&&cf.ValueKind==JsonValueKind.True;
                var sent=root.TryGetProperty("sent",out var se)&&se.ValueKind==JsonValueKind.True;
                integrationStatus=sent?"sent":configured?"configured":"not_configured";
            }
            else integrationStatus="error";
        }
        catch { integrationStatus="error"; }

        var contentType = res.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var fileName = res.Headers.TryGetValues("X-SGQ-File-Name", out var values) ? values.FirstOrDefault() : null;
        request.HttpContext.Response.Headers["X-SGQ-Integration-Status"]=integrationStatus;
        return Results.File(bytes, contentType, fileName ?? $"auditoria-{executionId}.docx");
    }
    catch (UnauthorizedAccessException e) { return Results.Json(Error(e.Message), statusCode: 401); }
});

app.Run();

public sealed class CreateAuditRequest
{
    public string RqCode { get; set; } = "";
    public string RqVersion { get; set; } = "";
    public string Titulo { get; set; } = "";
    public DateOnly? DataAvaliacao { get; set; }
    public string? MesReferencia { get; set; }
    public string? ResponsavelNome { get; set; }
    public int ProgressoTotal { get; set; }
    public bool FixedChecklist { get; set; }
}
public sealed class AuditAnswerRequest
{
    public string Resultado { get; set; } = "";
    public string? LocalRef { get; set; }
    public string? Observacao { get; set; }
    public decimal? Confianca { get; set; }
    public int ProgressoTotalEsperado { get; set; }
}
public sealed class AuditManualRecordRequest
{
    public string? Texto { get; set; }
    public string? FotoPath { get; set; }
    public string? FotoMime { get; set; }
    public string? Local { get; set; }
    public string? Area { get; set; }
}
public sealed class AuditManualObjectRequest
{
    public string Tipo { get; set; } = "";
    public string Identificacao { get; set; } = "";
    public string? Local { get; set; }
    public string? Observacao { get; set; }
    public string Status { get; set; } = "pendente";
}

public sealed class AuditMessageRequest
{
    public string RqCode { get; set; } = "";
    public string Message { get; set; } = "";
    public string? ImageDataUrl { get; set; }
    public JsonElement? Criteria { get; set; }
    public JsonElement? State { get; set; }
    public string? CurrentLocation { get; set; }
    public string? Area { get; set; }
    public string? PhotoPath { get; set; }
    public string? PhotoMime { get; set; }
    public bool FixedChecklist { get; set; }
    public int CriteriaCount { get; set; }
}

public sealed class InventoryPhotoRegisterRequest
{
    public string StoragePath { get; set; } = "";
}

public sealed class AuditTemplateRequest
{
    public string RqVersion { get; set; } = "";
    public string ArquivoNome { get; set; } = "";
    public string StoragePath { get; set; } = "";
}

public sealed class FinishAuditRequest
{
    public string? Observacao { get; set; }
}

public sealed class ChangeProcessItRequest
{
    public string ItVersionId { get; set; } = "";
    public bool Confirmado { get; set; }
}

public sealed class ProcessUpdateRequest
{
    public string? Cliente { get; set; }
    public string? NotaFiscal { get; set; }
    public string? Origem { get; set; }
    public string? Transporte { get; set; }
    public DateOnly? ChegadaCd { get; set; }
}
public sealed class CreateParentProcessRequest
{
    public string Codigo { get; set; } = "";
    public string Cliente { get; set; } = "";
    public string ItVersionId { get; set; } = "";
    public string? Origem { get; set; }
    public string? Transporte { get; set; }
    public DateOnly? ChegadaCd { get; set; }
}
public sealed class DeleteInspectionRequest
{
    public string? Numero { get; set; }
}

public sealed class ProductLookupRequest
{
    public string Codigo { get; set; } = "";
}
public sealed class AssistantRequest
{
    public string Mode { get; set; } = "analisar";
    public string? Question { get; set; }
    public JsonElement? Context { get; set; }
}
public sealed class AssistantConclusionRequest
{
    public JsonElement Payload { get; set; }
}

public sealed class InspectionChatRequest
{
    public string Message { get; set; } = "";
    public JsonElement? Context { get; set; }
}

public sealed class RegisterInspectionPhotosRequest
{
    public List<RegisterInspectionPhotoItem> Fotos { get; set; } = [];
}
public sealed class RegisterInspectionPhotoItem
{
    public string StoragePath { get; set; } = "";
    public string? Legenda { get; set; }
    public string? ProductId { get; set; }
    public string? ProductPhotoPath { get; set; }
}

public sealed class PhotoCaptionRequest
{
    public string? Legenda { get; set; }
}

public sealed class RetentionRequest
{
    public string? MotivoSemRetencao { get; set; }
    public List<RetentionItemRequest> Itens { get; set; } = [];
}
public sealed class RetentionItemRequest
{
    public string ProcessoItemId { get; set; } = "";
    public decimal Quantidade { get; set; }
    public string Endereco { get; set; } = "";
    public string? FotoCadastroPath { get; set; }
}
public sealed class CreateSampleRequest
{
    public string Sku { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string? Descricao { get; set; }
    public string? Lote { get; set; }
    public decimal Quantidade { get; set; }
    public string Endereco { get; set; } = "";
    public string Unidade { get; set; } = "conjunto";
}
public sealed class StockMoveRequest
{
    public string Tipo { get; set; } = "retirada";
    public decimal Quantidade { get; set; }
    public string? Endereco { get; set; }
    public string? Motivo { get; set; }
}
public sealed class RegisterItRequest
{
    public bool SomenteRascunho { get; set; }
    public string Codigo { get; set; } = "";
    public string Titulo { get; set; } = "";
    public string Versao { get; set; } = "";
    public DateOnly? Vigencia { get; set; }
    public string ArquivoNome { get; set; } = "";
    public string ArquivoStoragePath { get; set; } = "";
    public string? ArquivoMime { get; set; }
}

public sealed class RegisterUnitRequest
{
    public bool Conforme { get; set; }
    public string? Severidade { get; set; }
    public string? Descricao { get; set; }
    public string? ItemId { get; set; }
    public string? ChecklistId { get; set; }
}
public sealed class ChecklistResultRequest
{
    public string? Resultado { get; set; }
    public string? Severidade { get; set; }
    public int? QuantidadeNc { get; set; }
}
public sealed class SampleSummaryRequest
{
    public int TotalNaoConforme { get; set; }
}
public sealed class InternalNoteRequest
{
    public string? Texto { get; set; }
}
public sealed class DimConfigRequest
{
    public bool NaoAplicavel { get; set; }
    public string? Equipamento { get; set; }
    public string? CodigoEquipamento { get; set; }
    public string? Unidade { get; set; }
    public decimal? ValorNominal { get; set; }
    public decimal? Desvio { get; set; }
    public decimal? DesvioMenos { get; set; }
    public decimal? DesvioMais { get; set; }
    public string? EspecificacaoDesvio { get; set; }
    public string? TipoReferencia { get; set; }
    public string? ReferenciaOutro { get; set; }
}
public sealed class DimValueRequest
{
    public decimal Valor { get; set; }
    public string? Unidade { get; set; }
}
public sealed class TestResultRequest
{
    public string Resultado { get; set; } = "";
}
public sealed class FinishInspectionRequest
{
    public string Resultado { get; set; } = "";
    public string? Observacoes { get; set; }
}

public sealed class ReclassifyInspectionRequest
{
    public string Modo {get;set;}="contexto";
    public Guid[]? Selecionadas {get;set;}
    public Dictionary<string,int>? Unidades {get;set;}
    public Guid? ItVersionId {get;set;}
    public string? Nivel {get;set;}
    public string? Confirmacao {get;set;}
    public string? Motivo {get;set;}
}

public class CreateInspectionRequest
{
    public string? ProcessoId { get; set; }
    public string? SubprocessoCodigo { get; set; }
    public bool EhConjunto { get; set; } = false;
    public bool CriarIndependentes { get; set; }
    public Dictionary<string,string>? ItPorSku { get; set; }
    public Dictionary<string,string>? NivelPorSku { get; set; }
    internal string? BatchId { get; set; }
    internal string? BatchFingerprint { get; set; }
    internal string? BatchSkuSet { get; set; }
    internal int? BatchSkuCount { get; set; }
    public bool Iniciar { get; set; } = true;
    public string? RequestId { get; set; }
    public string Codigo { get; set; } = "";
    public string Cliente { get; set; } = "";
    public string? NotaFiscal { get; set; }
    public string? Origem { get; set; }
    public string? Transporte { get; set; }
    public DateOnly? ChegadaCd { get; set; }
    public DateOnly? DataInspecao { get; set; }
    public string ItVersionId { get; set; } = "";
    public string InspectionLevel { get; set; } = "I";
    public string? ObservacaoInterna { get; set; }
    public List<CreateInspectionItem> Itens { get; set; } = [];
}
public sealed class CreateInspectionItem
{
    public string? ProcessoItemId { get; set; }
    public string Sku { get; set; } = "";
    public string Nome { get; set; } = "";
    public string? CodigoCliente { get; set; }
    public decimal? QuantidadePv { get; set; }
    public string? NumeroPedidoPv { get; set; }
    public string? FstPv { get; set; }
    public string? Lote { get; set; }
    public string? Material { get; set; }
    public string? Capacidade { get; set; }
    public decimal Quantidade { get; set; }
    public decimal? QuantidadePorCaixa { get; set; }
    public decimal CaixasRecebidas { get; set; }
    public decimal CaixasInspecionadas { get; set; }
    public decimal UnidadesPorConjunto { get; set; } = 1;
    public string? FotoPrincipalPath { get; set; }
    public List<BoxDistribution>? DistribuicaoCaixas { get; set; }
}
public sealed class BoxDistribution
{
    public string? Tipo { get; set; }
    public decimal Caixas { get; set; }
    public decimal Unidades { get; set; }
}
public sealed class EditInspectionDataRequest : CreateInspectionRequest { }

public sealed class CorrectSampleSkuRequest {
    public string AmostraId { get; set; } = "";
    public string SkuAnterior { get; set; } = "";
    public string SkuCorreto { get; set; } = "";
    public string? Motivo { get; set; }
}
public sealed class CreateInventoryRequest { public string? Endereco { get; set; } }
public sealed class CountInventoryRequest {
    public string AmostraId { get; set; } = "";
    public decimal? Quantidade { get; set; }
}

public sealed record ItDraftInput(string? Versao);
public sealed record ItCriteriaInput(Guid Controle, JsonElement Itens);
