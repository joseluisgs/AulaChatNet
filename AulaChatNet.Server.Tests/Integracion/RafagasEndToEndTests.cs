using AulaChatNet.Server.Infrastructures;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Constantes;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Results;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AulaChatNet.Server.Tests.Integracion;

/// <summary>
///     Prueba de REDES del control de ráfagas (Fase 4.1): el ChatHub y los
///     servicios de verdad, Kestrel escuchando en un puerto aleatorio y un
///     cliente SignalR real mandando tandas.
///     <remarks>
///         Lo que aporta frente a las pruebas unitarias: que el aviso VIAJA por la
///         red (se serializa y deserializa igual que lo verá el cliente) y que el
///         intento rechazado NO se difunde al canal de nadie.
///     </remarks>
/// </summary>
[TestFixture]
public class RafagasEndToEndTests {
    [SetUp]
    public async Task SetUp() {
        // Misma configuración que el appsettings del servidor real, pero en
        // memoria y con una cuota corta: 3 mensajes cada 10 segundos, para
        // que el test dure lo justo y la ventana no caduque por el camino
        IConfigurationRoot configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                [$"{ChatConfig.Seccion}:HubRuta"] = Ruta,
                [$"{ChatConfig.Seccion}:Canales:0"] = "#general",
                [$"{ChatConfig.Seccion}:Canales:1"] = "#smr",
                [$"{ChatConfig.Seccion}:RafagaMensajes"] = "3",
                [$"{ChatConfig.Seccion}:RafagaVentanaSegundos"] = "10"
            })
            .Build();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0"); // puerto 0 = que elija el sistema
        builder.Logging.ClearProviders(); // sin esto, la salida de Kestrel ensucia la de los tests

        // Los MISMOS métodos de configuración que usa Program.cs del servidor
        builder.Services.AddChatSignalR();
        builder.Services.AddChatServices(configuracion);

        _servidor = builder.Build();
        _servidor.MapChatHub(configuracion);

        await _servidor.StartAsync();
    }

    [TearDown]
    public async Task TearDown() {
        foreach (HubConnection cliente in _clientes) {
            await cliente.DisposeAsync();
        }

        await _servidor.DisposeAsync();
    }

    private const string Ruta = "/rafaga";

    private WebApplication _servidor = null!;
    private readonly List<HubConnection> _clientes = [];

    /// <summary>Crea un cliente SignalR REAL conectado al servidor de prueba.</summary>
    /// <returns>La conexión, aún sin registrar en ningún canal.</returns>
    private async Task<HubConnection> CrearClienteAsync() {
        HubConnection cliente = new HubConnectionBuilder()
            .WithUrl($"{_servidor.Urls.First()}{Ruta}")
            .Build();

        _clientes.Add(cliente);
        await cliente.StartAsync();

        return cliente;
    }

    [Test]
    public async Task Enviar_RapidoDeMasElAvisoLlegaPorLaRedYNadaSeDifunde() {
        // Arrange: Ana entra en #general y escucha los mensajes del canal
        HubConnection ana = await CrearClienteAsync();

        var mensajes = new List<MensajeDto>();
        ana.On<MensajeDto>(ChatHubEventos.MensajeNuevo, m => mensajes.Add(m));

        Result<bool, DomainError> errorAlEntrar = await ana.InvokeAsync<Result<bool, DomainError>>(
            ChatHubMetodos.Conectar, "Ana", "#general");
        (errorAlEntrar is DomainError).Should().BeFalse("el alta debe salir bien");

        // Act: cuatro mensajes SIN esperar (la cuota es de 3)
        var resultados = new List<Result<bool, DomainError>>();
        for (int i = 1; i <= 4; i++) {
            resultados.Add(await ana.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Enviar, $"mensaje {i}"));
        }

        // Assert: los tres primeros pasan (cada uno en su caso de éxito) y el
        // cuarto ve el aviso por la red. Count con lambda es LINQ a objetos —
        // a diferencia de OnlyContain, que es expression tree y no admite `is`
        resultados[..3].Count(r => r is bool)
            .Should().Be(3, "los tres primeros deben haber salido bien");
if (resultados[3] is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Contain("Demasiados mensajes seguidos");

        // Y el canal se queda con los tres que SÍ cabían: el cuarto se cayó
        mensajes.Where(m => m.Tipo == TipoMensaje.Normal)
            .Should().HaveCount(3, "el intento rechazado no debe difundirse");
    }

    [Test]
    public async Task Enviar_CuotaPorConexion_OtrosUsuariosNoLaNotan() {
        // Arrange: dos clientes en el MISMO canal
        HubConnection ana = await CrearClienteAsync();
        HubConnection luis = await CrearClienteAsync();

        (await ana.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Conectar, "Ana", "#general")
            is DomainError).Should().BeFalse("el alta de Ana debe salir bien");
        (await luis.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Conectar, "Luis", "#general")
            is DomainError).Should().BeFalse("el alta de Luis debe salir bien");

        // Act: Ana agota SU cuota...
        var deAna = new List<Result<bool, DomainError>>();
        for (int i = 1; i <= 4; i++) {
            deAna.Add(await ana.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Enviar, $"ana {i}"));
        }

        // ... y Luis escribe a su ritmo
        Result<bool, DomainError> deLuis = await luis.InvokeAsync<Result<bool, DomainError>>(
            ChatHubMetodos.Enviar, "yo escribo lo mío");

        // Assert: la cuota es de la CONEXIÓN, no del canal ni del aula
        if (deAna[^1] is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Contain("Demasiados mensajes seguidos");
        (deLuis is DomainError).Should().BeFalse("la cuota de Ana no puede pagarla Luis");
    }
}
