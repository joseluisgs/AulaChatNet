using AulaChatNet.Server.Hubs;
using AulaChatNet.Server.Models;
using AulaChatNet.Server.Persistencia;
using AulaChatNet.Server.Services;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Constantes;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Results;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace AulaChatNet.Server.Tests.Hubs;

/// <summary>
///     Suite de tests para ChatHub.
///     Simula SignalR con Moq: un HubCallerContext por conexión, un proxy para
///     el caller y proxies POR GRUPO (canal), para comprobar QUIÉN recibe cada
///     evento y EN QUÉ CANAL (el historial SOLO al que entra; los mensajes al
///     grupo de su canal).
/// </summary>
[TestFixture]
public class ChatHubTests {
    [SetUp]
    public void Setup() {
        _config = new ChatConfig();

        // Poblamos la lista como haría el ConfigurationBinder con el
        // appsettings de Fase 1 (el binder AÑADE, por eso el default está vacío)
        _config.Canales.AddRange(["#general", "#smr", "#daw", "#asir", "#dam"]);

        _store = new ChatStore(Options.Create(_config));
        _logger = new Mock<ILogger<ChatHub>>();
        _rafagas = new Mock<IControlRafagas>();
        _rafagas.Setup(r => r.Intentar(It.IsAny<string>(), It.IsAny<DateTime>()))
            .Returns(true);
        _grupos = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        _aTodos = [];
        _porConexion = new Dictionary<string, List<Envio>>(StringComparer.OrdinalIgnoreCase);
    }

    private const string General = "#general";
    private const string Smr = "#smr";

    private ChatConfig _config = null!;
    private ChatStore _store = null!;
    private Mock<ILogger<ChatHub>> _logger = null!;

    /// <summary>
    ///     Control de ráfagas simulado: por defecto la cuota PASA, porque los
    ///     tests existentes mandan tandas largas sin esperar la ventana. Los de
    ///     ráfagas la agotan reconfigurando el mock.
    /// </summary>
    private Mock<IControlRafagas> _rafagas = null!;

    /// <summary>
    ///     Miembros de cada grupo simulado (grupo → conexiones), como hace
    ///     SignalR: los envíos a Clients.Group solo llega a quien se dio de alta
    ///     con Groups.AddToGroupAsync. Compartido por todos los hubs de un test.
    /// </summary>
    private Dictionary<string, HashSet<string>> _grupos = null!;

    /// <summary>
    ///     Eventos emitidos con Clients.All (compartido por todos los hubs del
    ///     test): aquí caen los broadcasts como EstadisticasActualizadas.
    /// </summary>
    private List<Envio> _aTodos = null!;

    /// <summary>
    ///     Eventos emitidos a una conexión CONCRETA: los de <c>Clients.Client</c>
    ///     (destino de los mensajes privados) y los de
    ///     <c>Clients.OthersInGroup</c>, que aquí se registran POR MIEMBRO para
    ///     poder mirar qué llegó a cada uno — y, sobre todo, qué NO le llegó al
    ///     que escribe. Compartido por todos los hubs del test.
    /// </summary>
    private Dictionary<string, List<Envio>> _porConexion = null!;

    // ── Dobles de SignalR ──

    /// <summary>Registro de una llamada a SendCoreAsync (evento emitido).</summary>
    private record Envio(string Metodo, object[] Argumentos);

    /// <summary>Hub simulado con sus listas de eventos emitidos.</summary>
    private sealed record HubSimulado(ChatHub Hub, List<Envio> AlCaller, Dictionary<string, List<Envio>> PorCanal);

    /// <summary>
    ///     Crea un hub con su propia conexión y proxies que graban lo emitido:
    ///     el caller registra en su lista y cada grupo (canal) en la suya.
    ///     Cada test crea los hubs que necesite (uno por conexión simulada).
    /// </summary>
    /// <param name="connectionId">Identificador de la conexión simulada.</param>
    private HubSimulado CrearHub(string connectionId) {
        var alCaller = new List<Envio>();
        var porCanal = new Dictionary<string, List<Envio>>(StringComparer.OrdinalIgnoreCase);

        Mock<ISingleClientProxy> proxyCaller = CrearProxy(alCaller);

        var clientes = new Mock<IHubCallerClients>();
        clientes.Setup(c => c.Caller).Returns(proxyCaller.Object);
        clientes.Setup(c => c.All).Returns(CrearProxy(_aTodos).Object);
        clientes.Setup(c => c.Group(It.IsAny<string>()))
            .Returns<string>(nombre => CrearProxy(ObtenerLista(porCanal, nombre)).Object);

        // Clients.Client(connectionId): el destino de los mensajes privados.
        // Sin esto, un hub que emitiera a una conexión concreta recibiría un
        // proxy nulo de Moq y el test no comprobaría NADA de a quién llegó.
        clientes.Setup(c => c.Client(It.IsAny<string>()))
            .Returns<string>(id => CrearProxy(ObtenerLista(_porConexion, id)).Object);

        // Clients.OthersInGroup(canal): todos los miembros MENOS esta
        // conexión (la señal de escritura no vuelve al que escribe). Se
        // resuelve en el MOMENTO de la llamada, porque los miembros van
        // cambiando según quién se dé de alta en cada test
        clientes.Setup(c => c.OthersInGroup(It.IsAny<string>()))
            .Returns<string>(canal => CrearProxyVarios(ListasDeMiembros(canal, connectionId)).Object);

        var hub = new ChatHub(_store, _rafagas.Object, Options.Create(_config), _logger.Object) {
            Context = Mock.Of<HubCallerContext>(c => c.ConnectionId == connectionId),
            Clients = clientes.Object,
            Groups = CrearGrupos()
        };

        return new HubSimulado(hub, alCaller, porCanal);
    }

    /// <summary>
    ///     Crea el gestor de grupos simulado: mantiene la PERTENENCIA real
    ///     (grupo → conexiones) para poder comprobar que el hub da de alta y da
    ///     de baja a cada conexión en su canal. Sin esto, un hub que envíe a
    ///     Clients.Group sin haberse dado de alta pasaría todos los tests.
    /// </summary>
    private IGroupManager CrearGrupos() {
        var grupos = new Mock<IGroupManager>();

        grupos.Setup(g => g.AddToGroupAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((conexion, grupo, _) => {
                if (!_grupos.TryGetValue(grupo, out HashSet<string>? miembros)) {
                    _grupos[grupo] = miembros = [];
                }

                miembros.Add(conexion);
            })
            .Returns(Task.CompletedTask);

        grupos.Setup(g => g.RemoveFromGroupAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((conexion, grupo, _) => {
                if (_grupos.TryGetValue(grupo, out HashSet<string>? miembros)) {
                    miembros.Remove(conexion);
                }
            })
            .Returns(Task.CompletedTask);

        return grupos.Object;
    }

    /// <summary>¿Está la conexión dada de alta en el grupo (canal) indicado?</summary>
    private bool EstaEnGrupo(string connectionId, string grupo) {
        return _grupos.TryGetValue(grupo, out HashSet<string>? miembros) && miembros.Contains(connectionId);
    }

    /// <summary>
    ///     Devuelve (creándola si hace falta) la lista de eventos registrados
    ///     bajo una clave: un CANAL o una CONEXIÓN, según qué dicte el test.
    /// </summary>
    private static List<Envio> ObtenerLista(Dictionary<string, List<Envio>> porCanal, string nombre) {
        if (!porCanal.TryGetValue(nombre, out List<Envio>? lista)) {
            porCanal[nombre] = lista = [];
        }

        return lista;
    }

    /// <summary>Crea un proxy simulado que registra cada evento en la lista dada.</summary>
    private static Mock<ISingleClientProxy> CrearProxy(List<Envio> envios) {
        var proxy = new Mock<ISingleClientProxy>();
        proxy.Setup(p => p.SendCoreAsync(
                It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object[], CancellationToken>((metodo, argumentos, _) =>
                envios.Add(new Envio(metodo, argumentos)))
            .Returns(Task.CompletedTask);

        return proxy;
    }

    /// <summary>
    ///     Listas de eventos de los miembros del canal, SIN la conexión dada:
    ///     así se comporta <c>Clients.OthersInGroup</c>, que no devuelve el aviso
    ///     a quien lo emitió.
    /// </summary>
    /// <param name="canal">Canal cuyos miembros se buscan.</param>
    /// <param name="excluida">Conexión que debe quedarse sin eventos.</param>
    private List<List<Envio>> ListasDeMiembros(string canal, string excluida) {
        var listas = new List<List<Envio>>();

        if (!_grupos.TryGetValue(canal, out HashSet<string>? miembros)) {
            return listas;
        }

        foreach (string conexion in miembros) {
            if (!conexion.Equals(excluida, StringComparison.OrdinalIgnoreCase)) {
                listas.Add(ObtenerLista(_porConexion, conexion));
            }
        }

        return listas;
    }

    /// <summary>Crea un proxy simulado que registra cada evento en TODAS las listas dadas.</summary>
    private static Mock<ISingleClientProxy> CrearProxyVarios(List<List<Envio>> destinos) {
        var proxy = new Mock<ISingleClientProxy>();
        proxy.Setup(p => p.SendCoreAsync(
                It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object[], CancellationToken>((metodo, argumentos, _) => {
                foreach (List<Envio> lista in destinos) {
                    lista.Add(new Envio(metodo, argumentos));
                }
            })
            .Returns(Task.CompletedTask);

        return proxy;
    }

    [Test]
    public async Task ConnectAsync_SinCanal_EntraEnElCanalPorDefecto() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        Result<bool, DomainError> resultado = await hub.ConnectAsync("Ana");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(General, "Ana"));
    }

    [Test]
    public async Task ConnectAsync_CanalEspecifico_EntraEnEseCanal() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        Result<bool, DomainError> resultado = await hub.ConnectAsync("Ana", "smr"); // sin almohadilla

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(Smr, "Ana"));
    }

    [Test]
    public async Task ConnectAsync_CanalDesconocido_DevuelveError() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        Result<bool, DomainError> resultado = await hub.ConnectAsync("Ana", "#facil");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Contain("#facil").And.Contain("#smr");
        _store.GetUsuarios(General).Should().BeEmpty();
    }

    [Test]
    public async Task ConnectAsync_NombreValido_EnviaElHistorialSoloAlQueEntra() {
        // Arrange
        (ChatHub hub, List<Envio> alCaller, _) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana");

        // Assert: el historial va SOLO al caller, sin saturar a los demás
        alCaller.Count(e => e.Metodo == ChatHubEventos.HistorialRecibido).Should().Be(1);
    }

    [Test]
    public async Task ConnectAsync_NombreValido_EmiteUnionYListaASuCanal() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana");

        // Assert
        List<Envio> eventos = ObtenerLista(porCanal, General);

        Envio[] avisos = eventos.Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        avisos.Should().ContainSingle();
        var mensaje = (MensajeDto)avisos[0].Argumentos[0];
        mensaje.Texto.Should().Be("Ana se ha unido al canal");
        mensaje.Tipo.Should().Be(TipoMensaje.Sistema);

        Envio[] listas = eventos.Where(e => e.Metodo == ChatHubEventos.ListaUsuariosActualizada).ToArray();
        listas.Should().ContainSingle();

        var usuarios = (IReadOnlyList<UsuarioConectadoDto>)listas[0].Argumentos[0];
        usuarios.Should().ContainSingle(u => u.Usuario == "Ana");
    }

    [Test]
    public async Task ConnectAsync_NombreValido_NoEmiteNadaEnLosDemasCanales() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana", "#smr");

        // Assert: #general no debe recibir nada
        ObtenerLista(porCanal, General).Should().BeEmpty();
    }

    [Test]
    public async Task ConnectAsync_NombreDeUnCaracter_DevuelveErrorDeLongitud() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        Result<bool, DomainError> resultado = await hub.ConnectAsync("A");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioLongitud);
        _store.GetUsuarios(General).Should().BeEmpty();
    }

    [Test]
    public async Task ConnectAsync_Nulo_DevuelveErrorVacio() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act: un cliente roto podría invocar el método sin argumentos
        Result<bool, DomainError> resultado = await hub.ConnectAsync(null);

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioVacio);
    }

    [Test]
    public async Task ConnectAsync_NombreEnUsoEnEseCanal_DevuelveErrorDuplicado() {
        // Arrange
        (ChatHub primero, _, _) = CrearHub("conn-1");
        ((await primero.ConnectAsync("Ana")) is DomainError).Should().BeFalse("se esperaba éxito");

        (ChatHub segundo, _, _) = CrearHub("conn-2");

        // Act: mismo nombre respetando mayúsculas
        Result<bool, DomainError> resultado = await segundo.ConnectAsync("ANA");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConflictError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioDuplicado);
        _store.GetUsuarios(General).Should().ContainSingle();
    }

    [Test]
    public async Task ConnectAsync_MismoNombreEnOtroCanal_SePermite() {
        // Arrange: una "Ana" en #general
        (ChatHub primero, _, _) = CrearHub("conn-1");
        ((await primero.ConnectAsync("Ana")) is DomainError).Should().BeFalse("se esperaba éxito");

        (ChatHub segundo, _, _) = CrearHub("conn-2");

        // Act: otra "Ana" entra en #smr
        Result<bool, DomainError> resultado = await segundo.ConnectAsync("Ana", "#smr");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        _store.GetUsuarios(General).Should().ContainSingle();
        _store.GetUsuarios(Smr).Should().ContainSingle();
    }

    [Test]
    public async Task ConnectAsync_MismaConexionDosVeces_DevuelveErrorDeConexion() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        ((await hub.ConnectAsync("Ana")) is DomainError).Should().BeFalse("se esperaba éxito");

        // Act
        Result<bool, DomainError> resultado = await hub.ConnectAsync("Luis");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConflictError>();
        fallo.Message.Should().Be("Esta conexión ya está registrada en el canal");
    }

    [Test]
    public async Task ConnectAsync_DaDeAltaLaConexionEnElGrupoDelCanal() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana");

        // Assert: sin el alta en el grupo, Clients.Group(canal) iría a un
        // grupo vacío y nadie recibiría los mensajes (fallo silencioso)
        EstaEnGrupo("conn-1", General).Should().BeTrue();
    }

    [Test]
    public async Task ConnectAsync_CanalDesconocido_NoDaDeAltaEnNingunGrupo() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana", "#facil");

        // Assert
        _grupos.Should().BeEmpty();
    }

    [Test]
    public async Task ConnectAsync_Conectado_EmiteEstadisticasATodos() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        await hub.ConnectAsync("Ana");

        // Assert: los contadores (total y por sala) van a TODOS, no solo al canal
        Envio[] eventos = _aTodos
            .Where(e => e.Metodo == ChatHubEventos.EstadisticasActualizadas).ToArray();
        eventos.Should().ContainSingle();

        var est = (EstadisticasDto)eventos[0].Argumentos[0];
        est.TotalConectados.Should().Be(1);
        est.Canales.Should().ContainSingle(c => c.Canal == General && c.Conectados == 1);
    }

    [Test]
    public async Task CambiarCanal_Valido_SaleDelGrupoViejo_YEntraEnElNuevo() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        EstaEnGrupo("conn-1", General).Should().BeTrue();

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync(Smr);

        // Assert: si no saliera del grupo viejo seguiría viendo #general
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        EstaEnGrupo("conn-1", General).Should().BeFalse();
        EstaEnGrupo("conn-1", Smr).Should().BeTrue();
    }

    [Test]
    public async Task CambiarCanal_AlMismoCanal_NoTocaLosGrupos() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act: mismo canal → null sin emitir nada (el cliente solo repinta)
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync(General);

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        EstaEnGrupo("conn-1", General).Should().BeTrue();
    }

    [Test]
    public async Task CambiarCanal_ActualizaLasEstadisticasGlobales() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        _aTodos.Clear();

        // Act
        ((await hub.CambiarCanalAsync(Smr)) is DomainError).Should().BeFalse("se esperaba éxito");

        // Assert: #general queda fuera del reparto y #smr pasa a 1
        Envio[] eventos = _aTodos
            .Where(e => e.Metodo == ChatHubEventos.EstadisticasActualizadas).ToArray();
        eventos.Should().ContainSingle();

        var est = (EstadisticasDto)eventos[0].Argumentos[0];
        est.TotalConectados.Should().Be(1);
        est.Canales.Should().ContainSingle(c => c.Canal == Smr && c.Conectados == 1);
    }

    [Test]
    public async Task CambiarCanal_Valido_EmiteSalidaEnElViejoYEntradaEnElNuevo() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        ObtenerLista(porCanal, General).Clear();
        ObtenerLista(porCanal, Smr).Clear();

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync("#smr");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        Envio[] salida = ObtenerLista(porCanal, General)
            .Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        salida.Should().ContainSingle();
        ((MensajeDto)salida[0].Argumentos[0]).Texto.Should().Be("Ana ha salido del canal");

        Envio[] entrada = ObtenerLista(porCanal, Smr)
            .Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        entrada.Should().ContainSingle();
        ((MensajeDto)entrada[0].Argumentos[0]).Texto.Should().Be("Ana se ha unido al canal");

        // Ambos canales reciben su lista actualizada
        ObtenerLista(porCanal, General)
            .Should().Contain(e => e.Metodo == ChatHubEventos.ListaUsuariosActualizada);
        ObtenerLista(porCanal, Smr)
            .Should().Contain(e => e.Metodo == ChatHubEventos.ListaUsuariosActualizada);
    }

    [Test]
    public async Task CambiarCanal_EnviaElHistorialDelNuevoCanalSoloAlQueCambia() {
        // Arrange
        (ChatHub hub, List<Envio> alCaller, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        alCaller.Clear();

        // Act
        await hub.CambiarCanalAsync(Smr);

        // Assert
        Envio[] historiales = alCaller.Where(e => e.Metodo == ChatHubEventos.HistorialRecibido).ToArray();
        historiales.Should().ContainSingle();
    }

    [Test]
    public async Task CambiarCanal_NombreOcupadoEnElDestino_DevuelveErrorYNoSeMueve() {
        // Arrange: otra "Ana" vive en #smr
        (ChatHub primero, _, _) = CrearHub("conn-1");
        ((await primero.ConnectAsync("Ana")) is DomainError).Should().BeFalse("se esperaba éxito");

        (ChatHub segundo, _, _) = CrearHub("conn-2");
        ((await segundo.ConnectAsync("Ana", "#smr")) is DomainError).Should().BeFalse("se esperaba éxito");

        // Act: la Ana de #general intenta ir a #smr
        Result<bool, DomainError> resultado = await primero.CambiarCanalAsync("#smr");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConflictError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioDuplicado);
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(General, "Ana"));
    }

    [Test]
    public async Task CambiarCanal_CanalDesconocido_DevuelveError() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync("#inexistente");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Contain("#inexistente");
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(General, "Ana"));
    }

    [Test]
    public async Task CambiarCanal_SinRegistro_DevuelveError() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync("#smr");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
    }

    [Test]
    public async Task CambiarCanal_AlCanalActual_DevuelveNullSinEmitirNada() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        ObtenerLista(porCanal, General).Clear();

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarCanalAsync("#GENERAL"); // mayúsculas

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        ObtenerLista(porCanal, General).Should().BeEmpty();
    }

    [Test]
    public async Task CambiarNick_NombreValido_EmiteElAvisoYLaListaEnSuCanal() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        ObtenerLista(porCanal, General).Clear();

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarNickAsync("Ana2");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        Envio[] avisos = ObtenerLista(porCanal, General)
            .Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        avisos.Should().ContainSingle();
        var mensaje = (MensajeDto)avisos[0].Argumentos[0];
        mensaje.Texto.Should().Be("Ana ahora se llama Ana2");
        mensaje.Tipo.Should().Be(TipoMensaje.Sistema);

        // El panel de conectados se actualiza con el nombre nuevo
        Envio[] listas = ObtenerLista(porCanal, General)
            .Where(e => e.Metodo == ChatHubEventos.ListaUsuariosActualizada).ToArray();
        listas.Should().ContainSingle();

        var usuarios = (IReadOnlyList<UsuarioConectadoDto>)listas[0].Argumentos[0];
        usuarios.Should().ContainSingle(u => u.Usuario == "Ana2");
    }

    [Test]
    public async Task CambiarNick_EntraEnElHistorialDeSuCanal() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        await hub.CambiarNickAsync("Ana2");

        // Assert: unión + cambio de nick en #general
        IReadOnlyList<MensajeDto> historial = _store.GetHistorial(General);
        historial.Should().HaveCount(2);
        historial[^1].Texto.Should().Be("Ana ahora se llama Ana2");
        historial[^1].Tipo.Should().Be(TipoMensaje.Sistema);
    }

    [Test]
    public async Task CambiarNick_NombreOcupado_DevuelveErrorYConservaElViejo() {
        // Arrange: Luis ya está en #general
        (ChatHub primero, _, _) = CrearHub("conn-1");
        await primero.ConnectAsync("Ana");

        (ChatHub segundo, _, _) = CrearHub("conn-2");
        await segundo.ConnectAsync("Luis");

        // Act: Ana intenta llamarse Luis
        Result<bool, DomainError> resultado = await primero.CambiarNickAsync("Luis");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConflictError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioDuplicado);
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(General, "Ana"));
    }

    [Test]
    public async Task CambiarNick_NombreInvalido_DevuelveErrorDeLongitud() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarNickAsync("A");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorUsuarioLongitud);
        _store.GetConexion("conn-1").Should().Be(new ConexionChat(General, "Ana"));
    }

    [Test]
    public async Task CambiarNick_SinRegistro_DevuelveError() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await hub.CambiarNickAsync("Ana2");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
    }

    [Test]
    public async Task CambiarNick_AlMismoNombre_DevuelveNullSinEmitirNada() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        ObtenerLista(porCanal, General).Clear();

        // Act: mayúsculas distintas, mismo nombre
        Result<bool, DomainError> resultado = await hub.CambiarNickAsync("ANA");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        ObtenerLista(porCanal, General).Should().BeEmpty();
    }

    [Test]
    public async Task SendAsync_ConexionNoRegistrada_DevuelveError() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-5");

        // Act: alguien que no se ha dado de alta intenta escribir
        Result<bool, DomainError> resultado = await hub.SendAsync("Buenas");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        porCanal.Should().BeEmpty();
    }

    [Test]
    public async Task SendAsync_MensajeValido_DifundeASuCanalYNoAlosDemas() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana", "#smr");
        ObtenerLista(porCanal, Smr).Clear();

        // Act
        Result<bool, DomainError> resultado = await hub.SendAsync("Buenas a todos");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        Envio[] difundidos = ObtenerLista(porCanal, Smr)
            .Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        difundidos.Should().ContainSingle();

        var mensaje = (MensajeDto)difundidos[0].Argumentos[0];
        mensaje.Usuario.Should().Be("Ana");
        mensaje.Texto.Should().Be("Buenas a todos");
        mensaje.Tipo.Should().Be(TipoMensaje.Normal);

        // #general no debe recibir nada
        ObtenerLista(porCanal, General).Should().BeEmpty();
    }

    [Test]
    public async Task SendAsync_MensajeValido_EntraEnElHistorialDeSuCanal() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        await hub.SendAsync("Buenas a todos");

        // Assert: unión + mensaje escrito en #general; #smr sigue vacío
        IReadOnlyList<MensajeDto> historial = _store.GetHistorial(General);
        historial.Should().HaveCount(2);
        historial[^1].Texto.Should().Be("Buenas a todos");
        historial[^1].Tipo.Should().Be(TipoMensaje.Normal);
        _store.GetHistorial(Smr).Should().BeEmpty();
    }

    [Test]
    public async Task SendAsync_Vacio_DevuelveErrorVacio() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.SendAsync("   ");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorMensajeVacio);
    }

    [Test]
    public async Task SendAsync_MensajeDeQuinientosUnCaracteres_DevuelveErrorDeLongitud() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.SendAsync(new string('a', 501));

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorMensajeLongitud);
    }

    [Test]
    public async Task EscribiendoAsync_SinRegistro_DevuelveErrorSinEmitirNada() {
        // Arrange: el hub es API pública y se invoca a pelo, así que se
        // defiende igual que los demás métodos
        (ChatHub hub, _, _) = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await hub.EscribiendoAsync();

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EscribiendoAsync_AUnCompanero_LosLlegaAElYNoAlQueEscribe() {
        // Arrange: Ana y Luis en el mismo canal
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        // Act
        Result<bool, DomainError> resultado = await ana.EscribiendoAsync();

        // Assert: a Luis le llega SOLO el nombre de Ana (sin texto: este
        // evento jamás lleva lo que se está escribiendo)
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        Envio[] avisos = ObtenerLista(_porConexion, "conn-luis")
            .Where(e => e.Metodo == ChatHubEventos.Escribiendo).ToArray();
        avisos.Should().ContainSingle();
        avisos[0].Argumentos[0].Should().Be("Ana");

        // ...y a Ana no: su propio indicador no es noticia para ella
        ObtenerLista(_porConexion, "conn-ana")
            .Where(e => e.Metodo == ChatHubEventos.Escribiendo).Should().BeEmpty();
    }

    [Test]
    public async Task EscribiendoAsync_NoLlegaAQuienEstaEnOtroCanal() {
        // Arrange: Marta está en #smr, no en la sala de Ana
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub marta, _, _) = CrearHub("conn-marta");
        await ana.ConnectAsync("Ana");
        await marta.ConnectAsync("Marta", "#smr");

        // Act
        await ana.EscribiendoAsync();

        // Assert
        ObtenerLista(_porConexion, "conn-marta")
            .Where(e => e.Metodo == ChatHubEventos.Escribiendo).Should().BeEmpty();
    }

    [Test]
    public async Task EscribiendoAsync_NoTocaElHistorialNiLaColaDeEscritura() {
        // Arrange: el store CON persistencia, el único camino hasta SQLite
        _store = new ChatStore(Options.Create(_config), new Mock<IMensajesRepository>().Object);

        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        // Se vacía la cola (las uniones SÍ se encolan) para que lo que venga
        // después sea solo culpa de lo que se prueba aquí
        while (_store.ColaEscritura.TryRead(out _)) { }

        int historialAntes = _store.GetHistorial(General).Count;

        // Act
        await ana.EscribiendoAsync();

        // Assert: ni una fila más de historial ni nada en la cola...
        _store.GetHistorial(General).Should().HaveCount(historialAntes);
        _store.ColaEscritura.TryRead(out _).Should().BeFalse();

        // ...y el CONTRASTE: un mensaje normal sí se encola. Sin esto, el
        // test aprobaría también con la cola rota, y eso sería peor
        await ana.SendAsync("Mensaje normal del canal");
        _store.ColaEscritura.TryRead(out (string Canal, MensajeDto Mensaje) pendiente).Should().BeTrue();
        pendiente.Mensaje.Texto.Should().Be("Mensaje normal del canal");
    }

    [Test]
    public async Task EnviarPrivadoAsync_ConexionNoRegistrada_DevuelveError() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-5");

        // Act: alguien que no se ha dado de alta intenta escribir en privado
        Result<bool, DomainError> resultado = await hub.EnviarPrivadoAsync("Luis", "Hola");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_AUnCompaneroDeCanal_LosLlegaALosDos() {
        // Arrange
        (ChatHub ana, List<Envio> alAna, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        // Act
        Result<bool, DomainError> resultado = await ana.EnviarPrivadoAsync("Luis", "¿nos vemos en el recreo?");

        // Assert: lo recibe el destinatario, por Clients.Client...
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        Envio[] recibidos = ObtenerLista(_porConexion, "conn-luis")
            .Where(e => e.Metodo == ChatHubEventos.PrivadoRecibido).ToArray();
        recibidos.Should().ContainSingle();

        // ...y el emisor lo recibe por Clients.Caller, con el MISMO objeto
        // (mismo Id): el eco lo pinta el servidor, no lo inventa el cliente
        Envio[] ecos = alAna.Where(e => e.Metodo == ChatHubEventos.PrivadoRecibido).ToArray();
        ecos.Should().ContainSingle();
        ecos[0].Argumentos[0].Should().Be(recibidos[0].Argumentos[0]);

        var privado = (MensajePrivadoDto)recibidos[0].Argumentos[0];
        privado.Emisor.Should().Be("Ana");
        privado.Destinatario.Should().Be("Luis");
        privado.Texto.Should().Be("¿nos vemos en el recreo?");
    }

    [Test]
    public async Task EnviarPrivadoAsync_AUnCompanero_NoLlegaNiAlCanalNiATerceros() {
        // Arrange: un tercero conectado en la MISMA sala no debe enterarse
        (ChatHub ana, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        (ChatHub roberto, List<Envio> alRoberto, _) = CrearHub("conn-roberto");

        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");
        await roberto.ConnectAsync("Roberto");
        ObtenerLista(porCanal, General).Clear();

        // Act
        await ana.EnviarPrivadoAsync("Luis", "Confidencia");

        // Assert: ni al GRUPO del canal...
        ObtenerLista(porCanal, General)
            .Where(e => e.Metodo == ChatHubEventos.PrivadoRecibido).Should().BeEmpty();

        // ...ni a la conexión del tercero
        alRoberto.Where(e => e.Metodo == ChatHubEventos.PrivadoRecibido).Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_DosHomonimosEnDistintosCanales_SoloAlcanzaAlDelTuyo() {
        // Arrange: Luis en #general y OTRO Luis en #smr. Sin mirar el canal,
        // "Luis" no identifica a una persona, y eso es lo que comprueba test
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luisGeneral, _, _) = CrearHub("conn-luis-general");
        (ChatHub luisSmr, _, _) = CrearHub("conn-luis-smr");

        await ana.ConnectAsync("Ana");
        await luisGeneral.ConnectAsync("Luis");
        await luisSmr.ConnectAsync("Luis", "#smr");

        // Act: Ana está en #general, así que su privado es para el Luis de SU sala
        Result<bool, DomainError> resultado = await ana.EnviarPrivadoAsync("luis", "Para el de mi sala");

        // Assert
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        ObtenerLista(_porConexion, "conn-luis-general")
            .Where(e => e.Metodo == ChatHubEventos.PrivadoRecibido).Should().ContainSingle();
        ObtenerLista(_porConexion, "conn-luis-smr").Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_AAlguienDeOtroCanal_DevuelveErrorDeDestino() {
        // Arrange: Ana en #general y Luis en #smr: no se pueden hablar
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis", "#smr");

        // Act
        Result<bool, DomainError> resultado = await ana.EnviarPrivadoAsync("Luis", "Hola");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Be(_config.ErrorPrivadoSinDestino("Luis"));
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_AUnNombreInexistente_DevuelveErrorDeDestino() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.EnviarPrivadoAsync("Maria", "¿Estás ahí?");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Be(_config.ErrorPrivadoSinDestino("Maria"));
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_AUnoMismo_DevuelveErrorSinBuscarDestino() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.EnviarPrivadoAsync("ana", "Hola, soy yo");

        // Assert: el nombre se compara sin distinguir mayúsculas, como todo
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be(_config.ErrorPrivadoAUnoMismo);
        _porConexion.Should().BeEmpty();
    }

    [Test]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public async Task EnviarPrivadoAsync_SinDestinatario_DevuelveError(string? destino) {
        // Arrange: el parser no deja pasar esto, pero el hub es PÚBLICO y
        // cualquiera puede invocarlo a pelo, así que se defiende solo
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");

        // Act
        Result<bool, DomainError> resultado = await hub.EnviarPrivadoAsync(destino, "Hola");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorPrivadoDestinoVacio);
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_TextoVacio_DevuelveElMismoErrorQueUnMensaje() {
        // Arrange
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        // Act: un privado se valida EXACTAMENTE igual que un mensaje normal
        Result<bool, DomainError> resultado = await ana.EnviarPrivadoAsync("Luis", "   ");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Be(_config.ErrorMensajeVacio);
        _porConexion.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivadoAsync_MensajeCorrecto_NoEntraEnElHistorialDelCanal() {
        // Arrange
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        int antes = _store.GetHistorial(General).Count;

        // Act
        await ana.EnviarPrivadoAsync("Luis", "Esto es una confidencia");

        // Assert: el historial sigue igual que al principio — ni una fila
        // más, y ninguna que contenga el texto. Sin esto, quien entre después
        // en #general se encontraría los privados de los demás.
        _store.GetHistorial(General).Should().HaveCount(antes);
        _store.GetHistorial(General)
            .Should().NotContain(m => m.Texto.Contains("confidencia", StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task EnviarPrivadoAsync_MensajeCorrecto_NoEntraEnLaColaDeEscritura() {
        // Arrange: el MISMO store que el de producción con persistencia (Fase 2),
        // que es el único camino que lleva mensajes a SQLite
        _store = new ChatStore(Options.Create(_config), new Mock<IMensajesRepository>().Object);

        (ChatHub ana, _, _) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        // Las uniones de los dos SÍ se encolan (son mensajes de sistema del
        // canal): se vacía la cola para que lo que venga después sea solo
        // culpa de lo que se prueba aquí
        while (_store.ColaEscritura.TryRead(out _)) { }

        // Act
        await ana.EnviarPrivadoAsync("Luis", "Esto no debe tocar el disco");

        // Assert: la cola sigue vacía — el privado no ha llegado ni a la
        // puerta de la base de datos...
        _store.ColaEscritura.TryRead(out _).Should().BeFalse();

        // ...y un mensaje normal del canal SÍ se encola. Sin este contraste,
        // el test aprobaría también con la cola rota, y eso sería peor
        await ana.SendAsync("Mensaje normal del canal");
        _store.ColaEscritura.TryRead(out (string Canal, MensajeDto Mensaje) pendiente).Should().BeTrue();
        pendiente.Mensaje.Texto.Should().Be("Mensaje normal del canal");
    }

    [Test]
    public async Task OnDisconnectedAsync_UsuarioRegistrado_EmiteLaSalidaYSuListaEnSuCanal() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana", "#smr");
        ObtenerLista(porCanal, Smr).Clear();

        // Act
        await hub.OnDisconnectedAsync(null);

        // Assert
        Envio[] avisos = ObtenerLista(porCanal, Smr)
            .Where(e => e.Metodo == ChatHubEventos.MensajeNuevo).ToArray();
        avisos.Should().ContainSingle();

        var salida = (MensajeDto)avisos[0].Argumentos[0];
        salida.Texto.Should().Be("Ana ha salido del canal");
        salida.Tipo.Should().Be(TipoMensaje.Sistema);

        ObtenerLista(porCanal, Smr)
            .Should().Contain(e => e.Metodo == ChatHubEventos.ListaUsuariosActualizada);
        _store.GetUsuarios(Smr).Should().BeEmpty();

        // Otros canales no se enteran
        ObtenerLista(porCanal, General).Should().BeEmpty();
    }

    [Test]
    public async Task OnDisconnectedAsync_SinRegistro_NoEmiteNada() {
        // Arrange: una pestaña que se abre y se cierra sin escribir nada
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-9");

        // Act
        await hub.OnDisconnectedAsync(null);

        // Assert
        porCanal.Should().BeEmpty();
    }

    [Test]
    public async Task OnDisconnectedAsync_ActualizaLasEstadisticasSinElQueSeFue() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana", Smr);
        _aTodos.Clear();

        // Act
        await hub.OnDisconnectedAsync(null);

        // Assert: nadie queda en el reparto global
        Envio[] eventos = _aTodos
            .Where(e => e.Metodo == ChatHubEventos.EstadisticasActualizadas).ToArray();
        eventos.Should().ContainSingle();

        var est = (EstadisticasDto)eventos[0].Argumentos[0];
        est.TotalConectados.Should().Be(0);
        est.Canales.Should().BeEmpty();
    }

    [Test]
    public async Task OnDisconnectedAsync_ConExcepcion_NoLanzaYEmiteLaSalida() {
        // Arrange
        (ChatHub hub, _, Dictionary<string, List<Envio>> porCanal) = CrearHub("conn-1");
        await hub.ConnectAsync("Ana");
        ObtenerLista(porCanal, General).Clear();

        // Act: caída por excepción (corte de red...)
        Func<Task> acto = async () => await hub.OnDisconnectedAsync(new Exception("Corte de red"));

        // Assert
        await acto.Should().NotThrowAsync();
        ObtenerLista(porCanal, General)
            .Should().Contain(e => e.Metodo == ChatHubEventos.MensajeNuevo);
    }

    [Test]
    public async Task ObtenerUsuarios_DeOtroCanal_DevuelveLaListaSinEstarEnEl() {
        // Arrange: Ana en #general, Luis en #smr; NO hay que estar en la sala
        (ChatHub primero, _, _) = CrearHub("conn-1");
        await primero.ConnectAsync("Ana");
        (ChatHub segundo, _, _) = CrearHub("conn-2");
        await segundo.ConnectAsync("Luis", Smr);

        // Act: Luis consulta #general sin cambiar de canal
        IReadOnlyList<UsuarioConectadoDto>? usuarios = await segundo.ObtenerUsuariosAsync(General);

        // Assert
        usuarios.Should().ContainSingle(u => u.Usuario == "Ana");
    }

    [Test]
    public async Task ObtenerUsuarios_CanalDesconocido_DevuelveNull() {
        // Arrange
        (ChatHub hub, _, _) = CrearHub("conn-1");

        // Act
        IReadOnlyList<UsuarioConectadoDto>? usuarios = await hub.ObtenerUsuariosAsync("#facil");

        // Assert: null = "el servidor no conoce ese canal"
        usuarios.Should().BeNull();
    }

    [Test]
    public async Task ObtenerUsuarios_SinRegistro_DevuelveLaListaIgual() {
        // Arrange: una pestaña puede consultar ANTES de darse de alta
        (ChatHub consultador, _, _) = CrearHub("conn-9");

        // Act
        IReadOnlyList<UsuarioConectadoDto>? usuarios = await consultador.ObtenerUsuariosAsync(General);

        // Assert
        usuarios.Should().NotBeNull();
    }

    [Test]
    public async Task ReaccionarAsync_SinRegistro_DevuelveErrorSinEmitirNada() {
        // Arrange: el hub es API pública y se invoca a pelo, así que se
        // defiende igual que los demás métodos
        HubSimulado simulado = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await simulado.Hub.ReaccionarAsync(Guid.NewGuid(), "👍");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        simulado.PorCanal.Should().BeEmpty();
    }

    [Test]
    public async Task ReaccionarAsync_EmojiNoAdmitido_DevuelveErrorConLaLista() {
        // Arrange: registrado, pero con un emoji fuera de la lista cerrada
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana");

        // Act: primero se valida el emoji, antes incluso de mirar el mensaje
        Result<bool, DomainError> resultado = await ana.Hub.ReaccionarAsync(Guid.NewGuid(), "🔥");

        // Assert: se explica el error Y se enseña la lista, para no dejar
        // al usuario con un "no" sin más
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        fallo.Message.Should().Contain("Emoji no admitido");
        fallo.Message.Should().Contain("👍");
        ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.ReaccionActualizada).Should().BeEmpty();
    }

    [Test]
    public async Task ReaccionarAsync_AUnMensaje_DifiundeElEstadoAlCanal() {
        // Arrange: Ana escribe un mensaje de persona (los de sistema no valen)
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado luis = CrearHub("conn-luis");
        await ana.Hub.ConnectAsync("Ana");
        await luis.Hub.ConnectAsync("Luis");
        await ana.Hub.SendAsync("¿Alguien ha entendido el ejercicio 3?");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await ana.Hub.ReaccionarAsync(mensaje.Id, "👍");

        // Assert: sin error y con la emisión al GRUPO del canal, en el que
        // están dados de alta los dos (el emisor incluido: él también debe
        // ver su propio chip)
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        EstaEnGrupo("conn-ana", General).Should().BeTrue();
        EstaEnGrupo("conn-luis", General).Should().BeTrue();

        List<Envio> emitidos = ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.ReaccionActualizada);
        emitidos.Should().ContainSingle();

        ReaccionesMensajeDto dto = emitidos[0].Argumentos[0].Should().BeOfType<ReaccionesMensajeDto>().Subject;
        dto.IdMensaje.Should().Be(mensaje.Id);
        dto.Reacciones.Should().ContainSingle()
            .Which.Personas.Should().Equal("Ana");
    }

    [Test]
    public async Task ReaccionarAsync_SegundaVez_QuitaElChipYSeDifundeVacio() {
        // Arrange
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);
        await ana.Hub.ReaccionarAsync(mensaje.Id, "👍");

        // Act: el mismo gesto otra vez es quitar, no duplicar
        Result<bool, DomainError> resultado = await ana.Hub.ReaccionarAsync(mensaje.Id, "👍");

        // Assert: el estado llega VACÍO, que es como el cliente sabe que
        // debe borrar la fila de reacciones entera
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");
        List<Envio> emitidos = ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.ReaccionActualizada);
        emitidos.Should().HaveCount(2);

        ReaccionesMensajeDto vacio = emitidos[1].Argumentos[0].Should().BeOfType<ReaccionesMensajeDto>().Subject;
        vacio.IdMensaje.Should().Be(mensaje.Id);
        vacio.Reacciones.Should().BeEmpty();
    }

    [Test]
    public async Task ReaccionarAsync_AUnMensajeDeOtroCanal_DevuelveError() {
        // Arrange: Marta escribe en #smr...
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado marta = CrearHub("conn-marta");
        await ana.Hub.ConnectAsync("Ana");
        await marta.Hub.ConnectAsync("Marta", Smr);
        await marta.Hub.SendAsync("Hola desde smr");
        MensajeDto mensajeSmr = _store.GetHistorial(Smr).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act: ...y Ana, desde #general, intenta reaccionarle
        Result<bool, DomainError> resultado = await ana.Hub.ReaccionarAsync(mensajeSmr.Id, "👍");

        // Assert: el mensaje no está en SU canal, y el error es el mismo que
        // el de un mensaje que ya salió de la caché
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Be("Ese mensaje ya no está en el canal");
        ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.ReaccionActualizada).Should().BeEmpty();
    }

    [Test]
    public async Task ReaccionarAsync_AUnMensajeDeSistema_DevuelveError() {
        // Arrange: la unión de Ana al canal es un aviso, no un mensaje suyo
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        await ana.ConnectAsync("Ana");
        MensajeDto aviso = _store.GetHistorial(General).Single(m => m.Tipo == TipoMensaje.Sistema);

        // Act
        Result<bool, DomainError> resultado = await ana.ReaccionarAsync(aviso.Id, "👍");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Be("Ese mensaje ya no está en el canal");
    }

    [Test]
    public async Task ReaccionarAsync_NoTocaElHistorialNiLaColaDeEscritura() {
        // Arrange: el store CON persistencia, el único camino hasta SQLite
        _store = new ChatStore(Options.Create(_config), new Mock<IMensajesRepository>().Object);

        (ChatHub ana, _, _) = CrearHub("conn-ana");
        await ana.ConnectAsync("Ana");
        await ana.SendAsync("Mensaje normal del canal");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Se vacía la cola (las uniones y los mensajes SÍ se encolan) para
        // que lo que venga después sea solo culpa de lo que se prueba aquí
        while (_store.ColaEscritura.TryRead(out _)) { }

        // Act
        await ana.ReaccionarAsync(mensaje.Id, "👍");

        // Assert: ni una fila más de historial ni nada en la cola...
        _store.GetHistorial(General).Should().HaveCount(c => c > 0);
        _store.ColaEscritura.TryRead(out _).Should().BeFalse();

        // ...y el CONTRASTE: un mensaje normal sí se encola. Sin esto, el
        // test aprobaría también con la cola rota, y eso sería peor
        await ana.SendAsync("Otro mensaje");
        _store.ColaEscritura.TryRead(out (string Canal, MensajeDto Mensaje) pendiente).Should().BeTrue();
        pendiente.Mensaje.Texto.Should().Be("Otro mensaje");
    }

    [Test]
    public async Task ConnectAsync_EnviaLasReaccionesDelHistorialSoloAlQueEntra() {
        // Arrange: Ana deja un mensaje con chip en #general...
        (ChatHub ana, _, _) = CrearHub("conn-ana");
        await ana.ConnectAsync("Ana");
        await ana.SendAsync("¿Nos vemos el jueves?");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);
        await ana.ReaccionarAsync(mensaje.Id, "😂");

        // Act: ...y Luis entra DESPUÉS
        HubSimulado luis = CrearHub("conn-luis");
        await luis.Hub.ConnectAsync("Luis");

        // Assert: a Luis le llega el snapshot SOLO a él (Clients.Caller),
        // con el chip que Ana puso antes de que llegara
        var snapshots = luis.AlCaller.Where(e => e.Metodo == ChatHubEventos.ReaccionesRecibidas).ToList();
        snapshots.Should().ContainSingle();

        var reacciones = (IReadOnlyList<ReaccionesMensajeDto>)snapshots[0].Argumentos[0];
        reacciones.Should().ContainSingle();
        reacciones[0].IdMensaje.Should().Be(mensaje.Id);
        reacciones[0].Reacciones.Should().ContainSingle()
            .Which.Personas.Should().Equal("Ana");
    }

    [Test]
    public async Task CambiarCanalAsync_EnviaLasReaccionesDelNuevoCanalSoloAlQueCambia() {
        // Arrange: Marta deja un mensaje con chip en #smr...
        (ChatHub marta, _, _) = CrearHub("conn-marta");
        await marta.ConnectAsync("Marta", Smr);
        await marta.SendAsync("Ejercicio 3 resuelto");
        MensajeDto mensaje = _store.GetHistorial(Smr).Last(m => m.Tipo == TipoMensaje.Normal);
        await marta.ReaccionarAsync(mensaje.Id, "👍");

        // Act: Ana, que estaba en #general, se muda a #smr
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana");
        await ana.Hub.CambiarCanalAsync(Smr);

        // Assert: el snapshot del nuevo canal llega SOLO a ella
        var snapshots = ana.AlCaller.Where(e => e.Metodo == ChatHubEventos.ReaccionesRecibidas).ToList();
        snapshots.Should().HaveCount(2);
        var reacciones = (IReadOnlyList<ReaccionesMensajeDto>)snapshots[^1].Argumentos[0];
        reacciones.Should().ContainSingle()
            .Which.IdMensaje.Should().Be(mensaje.Id);
    }

    [Test]
    public async Task SendAsync_CuotaDeRafagasAgotada_DevuelveElAvisoSinEmitir() {
        // Arrange: la ventana de la conexión está llena
        _rafagas.Setup(r => r.Intentar(It.IsAny<string>(), It.IsAny<DateTime>()))
            .Returns(false);

        HubSimulado ana = CrearHub("conn-1");
        await ana.Hub.ConnectAsync("Ana", General);

        // El alta ha emitido su mensaje de sistema: apuntamos CUÁNTOS hay
        // ANTES del intento rechazado, no asumimos que la lista está vacía
        int emitidos = ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.MensajeNuevo).Count;

        // Act
        Result<bool, DomainError> resultado = await ana.Hub.SendAsync("este mensaje no debe pasar");

        // Assert: el cliente ve el aviso (con su TIPO: es una regla de negocio,
        // no una falta de forma) y el canal queda intacto
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be(_config.AvisoRafaga);
        ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.MensajeNuevo)
            .Count.Should().Be(emitidos, "con la cuota agotada no se difunde nada");
        _store.GetHistorial(General)
            .Should().NotContain(m => m.Texto == "este mensaje no debe pasar");
    }

    [Test]
    public async Task SendAsync_MensajeVacio_NoConsultaLaCuota() {
        // Arrange
        HubSimulado ana = CrearHub("conn-1");
        await ana.Hub.ConnectAsync("Ana", General);

        // Act: un mensaje inválido devuelve SU error de validación
        Result<bool, DomainError> resultado = await ana.Hub.SendAsync("   ");

        // Assert: la cuota se consulta DESPUÉS de validar, así que un
        // mensaje malformado ni siquiera la toca (no gasta cuota ajena)
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        _rafagas.Verify(r => r.Intentar(It.IsAny<string>(), It.IsAny<DateTime>()),
            Times.Never);
    }

    [Test]
    public async Task EnviarPrivado_CuotaDeRafagasAgotada_DevuelveElAvisoSinEmitir() {
        // Arrange
        _rafagas.Setup(r => r.Intentar(It.IsAny<string>(), It.IsAny<DateTime>()))
            .Returns(false);

        HubSimulado ana = CrearHub("conn-1");
        await ana.Hub.ConnectAsync("Ana", General);

        // Act: los privados son escritura del aula y comparten la cuota
        Result<bool, DomainError> resultado = await ana.Hub.EnviarPrivadoAsync("Luis", "hola");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be(_config.AvisoRafaga);
        ana.AlCaller.Should()
            .NotContain(e => e.Metodo == ChatHubEventos.PrivadoRecibido);
    }

    [Test]
    public async Task OnDisconnectedAsync_LaConexionSeVa_BorraSuCuotaDeRafagas() {
        // Arrange
        HubSimulado ana = CrearHub("conn-1");

        // Act: al morir la conexión, su ventana se olvida — si no, el
        // diccionario del singleton crecería mientras el servidor vive
        await ana.Hub.OnDisconnectedAsync(null);

        // Assert
        _rafagas.Verify(r => r.Limpiar("conn-1"), Times.Once);
    }

    [Test]
    public async Task SendAsync_ConMencion_AvisaSoloAQuienNombran() {
        // Arrange: Ana y Luis en #general; Marta en #smr
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana", General);

        HubSimulado luis = CrearHub("conn-luis");
        await luis.Hub.ConnectAsync("Luis", General);

        HubSimulado marta = CrearHub("conn-marta");
        await marta.Hub.ConnectAsync("Marta", Smr);

        // Act: Luis menciona a Ana
        await luis.Hub.SendAsync("@Ana, ¿me pasas el ejercicio 3?");

        // Assert: el mensaje SÍ va al canal de Luis (el filtro por Tipo deja
        // fuera el mensaje de sistema de su alta en la sala)...
        ObtenerListaEventos(luis.PorCanal, General, ChatHubEventos.MensajeNuevo)
            .Where(e => ((MensajeDto)e.Argumentos[0]).Tipo == TipoMensaje.Normal)
            .Should().ContainSingle("la mención no cambia el destino del mensaje");

        // ...y el aviso dirigido llega SOLO a la conexión de Ana (el destino
        // Clients.Client(id) se registra en el mapa POR CONEXIÓN, el mismo
        // camino que usan los privados, no en el del caller)
        var avisosAna = ObtenerLista(_porConexion, "conn-ana")
            .Where(e => e.Metodo == ChatHubEventos.MencionRecibida).ToList();
        avisosAna.Should().ContainSingle();

        var mencion = (MencionDto)avisosAna[0].Argumentos[0];
        mencion.Emisor.Should().Be("Luis");
        mencion.Canal.Should().Be(General);
        mencion.Texto.Should().Contain("@Ana");

        ObtenerLista(_porConexion, "conn-luis").Should()
            .NotContain(e => e.Metodo == ChatHubEventos.MencionRecibida);
        ObtenerLista(_porConexion, "conn-marta").Should()
            .NotContain(e => e.Metodo == ChatHubEventos.MencionRecibida);
    }

    [Test]
    public async Task SendAsync_MencionandoseASiMismo_NoSeAvisa() {
        // Arrange
        HubSimulado luis = CrearHub("conn-luis");
        await luis.Hub.ConnectAsync("Luis", General);

        // Act
        await luis.Hub.SendAsync("@Luis toma nota");

        // Assert: mencionarte a ti no es noticia (pero el mensaje sale, y
        // el filtro por Tipo deja fuera el mensaje de sistema de su alta)
        ObtenerLista(_porConexion, "conn-luis").Should()
            .NotContain(e => e.Metodo == ChatHubEventos.MencionRecibida);
        ObtenerListaEventos(luis.PorCanal, General, ChatHubEventos.MensajeNuevo)
            .Where(e => ((MensajeDto)e.Argumentos[0]).Tipo == TipoMensaje.Normal)
            .Should().ContainSingle();
    }

    [Test]
    public async Task SendAsync_MencionAAlguienNoConectado_ElMensajeSaleIgual() {
        // Arrange: Luis escribe mencionando a Diego, que no está
        HubSimulado luis = CrearHub("conn-luis");
        await luis.Hub.ConnectAsync("Luis", General);

        // Act
        await luis.Hub.SendAsync("@Diego, ¿vuelves mañana?");

        // Assert: una mención no es una entrega garantizada — el mensaje es
        // un mensaje normal y no se avisa a nadie (el filtro por Tipo deja
        // fuera el mensaje de sistema de su alta)
        ObtenerListaEventos(luis.PorCanal, General, ChatHubEventos.MensajeNuevo)
            .Where(e => ((MensajeDto)e.Argumentos[0]).Tipo == TipoMensaje.Normal)
            .Should().ContainSingle();
        ObtenerLista(_porConexion, "conn-luis").Should()
            .NotContain(e => e.Metodo == ChatHubEventos.MencionRecibida);
    }

    [Test]
    public async Task SendAsync_SinArrobas_NoSeEmiteNingunAviso() {
        // Arrange
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana", General);

        HubSimulado luis = CrearHub("conn-luis");
        await luis.Hub.ConnectAsync("Luis", General);

        // Act
        await luis.Hub.SendAsync("Buenas a todos");

        // Assert
        ObtenerLista(_porConexion, "conn-ana").Should()
            .NotContain(e => e.Metodo == ChatHubEventos.MencionRecibida);
    }

    [Test]
    public async Task ObtenerHistorialAsync_SinRegistro_DevuelveNull() {
        // Arrange: la conexión existe, pero nunca se dio de alta en nada
        (ChatHub hub, _, _) = CrearHub("conn-vaga");

        // Act: sin registro no hay canal propio, y sin canal no hay nada
        // que paginar — null es el "no estás registrado" de este método
        IReadOnlyList<MensajeDto>? pagina = await hub.ObtenerHistorialAsync(DateTime.UtcNow, 10);

        // Assert
        pagina.Should().BeNull();
    }

    [Test]
    public async Task ObtenerHistorialAsync_PideElHistorialDelSuPropioCanal() {
        // Arrange: un store CON repositorio mockeado, que es el único
        // camino hasta la paginación (la caché no guarda nada anterior a lo
        // que el cliente ya ve)
        var muyViejo = new MensajeDto(
            Guid.NewGuid(), "Ana", "de la noche de los tiempos",
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), TipoMensaje.Normal);

        var repo = new Mock<IMensajesRepository>();
        repo.Setup(r => r.GetAnterioresAsync(
                General, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([muyViejo]);

        _store = new ChatStore(Options.Create(_config), repo.Object);

        (ChatHub hub, _, _) = CrearHub("conn-ana");
        await hub.ConnectAsync("Ana"); // entra en #general por defecto

        // Act
        IReadOnlyList<MensajeDto>? pagina = await hub.ObtenerHistorialAsync(muyViejo.Timestamp, 10);

        // Assert: el pedido sale al DE ÉL. El canal NO es parámetro del
        // método, sino que sale del registro, así que no hay ni forma de
        // mirar la sala de al lado
        pagina.Should().Equal(muyViejo);
        repo.Verify(r => r.GetAnterioresAsync(
            General, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ObtenerHistorialAsync_PideMasDeLoPermitido_LimitaElTamanioDePagina() {
        // Arrange: esta suite trabaja con HistorialMaximo = 25 (el valor
        // por defecto de ChatConfig); alguien podría pedir mil de golpe
        var repo = new Mock<IMensajesRepository>();
        repo.Setup(r => r.GetAnterioresAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<MensajeDto>());

        _store = new ChatStore(Options.Create(_config), repo.Object);

        (ChatHub hub, _, _) = CrearHub("conn-ana");
        await hub.ConnectAsync("Ana");

        // Act
        await hub.ObtenerHistorialAsync(DateTime.UtcNow, 1_000);

        // Assert: la petición que llega al repositorio va LIMITADA al tope
        repo.Verify(r => r.GetAnterioresAsync(
            General, It.IsAny<DateTime>(), 25, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ObtenerHistorialAsync_NoEmiteNadaANadie() {
        // Arrange
        (ChatHub ana, List<Envio> alAna, Dictionary<string, List<Envio>> porCanalAna) = CrearHub("conn-ana");
        (ChatHub luis, _, _) = CrearHub("conn-luis");
        await ana.ConnectAsync("Ana");
        await luis.ConnectAsync("Luis");

        int emitidosAntes = alAna.Count + _aTodos.Count
                                        + porCanalAna.Sum(p => p.Value.Count) + _porConexion.Sum(p => p.Value.Count);

        // Act: una consulta es una consulta
        await ana.ObtenerHistorialAsync(DateTime.UtcNow, 10);

        // Assert: ni evento al canal, ni a la otra conexión, ni al propio
        // preguntón — la respuesta vuelve por el RETORNO de la invocación,
        // que este doble ni siquiera registra
        int emitidosDespues = alAna.Count + _aTodos.Count
                                          + porCanalAna.Sum(p => p.Value.Count) + _porConexion.Sum(p => p.Value.Count);

        emitidosDespues.Should().Be(emitidosAntes);
    }

    [Test]
    public async Task EditarMensajeAsync_SinRegistro_DevuelveErrorSinEmitirNada() {
        // Arrange: el hub es API pública y se invoca a pelo, así que se
        // defiende igual que los demás métodos
        HubSimulado simulado = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await simulado.Hub.EditarMensajeAsync(Guid.NewGuid(), "Texto nuevo");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        simulado.PorCanal.Should().BeEmpty();
    }

    [Test]
    public async Task EditarMensajeAsync_ConTextoVacio_DevuelveErrorDeValidacion() {
        // Arrange: una edición no es una puerta trasera para saltarse la
        // validación de un envío normal
        HubSimulado ana = CrearHub("conn-ana");
        await ana.Hub.ConnectAsync("Ana");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await ana.Hub.EditarMensajeAsync(mensaje.Id, "   ");

        // Assert: el MISMO validador que un envío, y sin emitir nada
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ValidationError>();
        ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.MensajeEditado).Should().BeEmpty();
    }

    [Test]
    public async Task EditarMensajeAsync_MensajePropio_DifundeElMensajeEditadoAlCanal() {
        // Arrange: Ana y Luis en #general; Ana escribe y luego edita
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado luis = CrearHub("conn-luis");
        await ana.Hub.ConnectAsync("Ana");
        await luis.Hub.ConnectAsync("Luis");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await ana.Hub.EditarMensajeAsync(mensaje.Id, "Buenas tardes a todos");

        // Assert: sin error y con la emisión al GRUPO del canal (el emisor
        // incluido: él también debe ver el texto nuevo en su fila)
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        List<Envio> emitidos = ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.MensajeEditado);
        emitidos.Should().ContainSingle();

        // El payload es el mensaje COMPLETO con el MISMO Id — los clientes
        // buscan por Id y sustituyen su fila en el sitio donde estaba
        MensajeDto dto = emitidos[0].Argumentos[0].Should().BeOfType<MensajeDto>().Subject;
        dto.Id.Should().Be(mensaje.Id);
        dto.Texto.Should().Be("Buenas tardes a todos");
        dto.Editado.Should().BeTrue();
        dto.Timestamp.Should().Be(mensaje.Timestamp, "la hora es el cursor de paginación");
    }

    [Test]
    public async Task EditarMensajeAsync_MensajeDeOtro_DevuelveErrorSinEmitir() {
        // Arrange: el mensaje es de Ana y Luis intenta editarlo
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado luis = CrearHub("conn-luis");
        await ana.Hub.ConnectAsync("Ana");
        await luis.Hub.ConnectAsync("Luis");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await luis.Hub.EditarMensajeAsync(mensaje.Id, "Texto ajeno");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("Solo puedes modificar tus propios mensajes");
        ObtenerListaEventos(luis.PorCanal, General, ChatHubEventos.MensajeEditado).Should().BeEmpty();
    }

    [Test]
    public async Task EditarMensajeAsync_DeOtraSala_DevuelveError() {
        // Arrange: Marta escribe en #smr...
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado marta = CrearHub("conn-marta");
        await ana.Hub.ConnectAsync("Ana");
        await marta.Hub.ConnectAsync("Marta", Smr);
        await marta.Hub.SendAsync("Hola desde smr");
        MensajeDto mensajeSmr = _store.GetHistorial(Smr).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act: ...y Ana, desde #general, intenta editarlo. El canal sale del
        // REGISTRO de la conexión (patrón de la Fase 4.3): no hay ni forma
        // de pasarle la sala de al lado
        Result<bool, DomainError> resultado = await ana.Hub.EditarMensajeAsync(mensajeSmr.Id, "Texto trucado");

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<NotFoundError>();
        fallo.Message.Should().Be("Ese mensaje ya no está en el canal");
    }

    [Test]
    public async Task BorrarMensajeAsync_SinRegistro_DevuelveErrorSinEmitirNada() {
        // Arrange
        HubSimulado simulado = CrearHub("conn-9");

        // Act
        Result<bool, DomainError> resultado = await simulado.Hub.BorrarMensajeAsync(Guid.NewGuid());

        // Assert
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No estás registrado en el canal, vuelve a conectarte");
        simulado.PorCanal.Should().BeEmpty();
    }

    [Test]
    public async Task BorrarMensajeAsync_MensajePropio_DifundeElIdAlCanal() {
        // Arrange
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado luis = CrearHub("conn-luis");
        await ana.Hub.ConnectAsync("Ana");
        await luis.Hub.ConnectAsync("Luis");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await ana.Hub.BorrarMensajeAsync(mensaje.Id);

        // Assert: con el Id basta — cada cliente quita la fila si la tiene
        (resultado is DomainError).Should().BeFalse("se esperaba éxito");

        List<Envio> emitidos = ObtenerListaEventos(ana.PorCanal, General, ChatHubEventos.MensajeBorrado);
        emitidos.Should().ContainSingle();
        emitidos[0].Argumentos[0].Should().Be(mensaje.Id);

        // ...y el mensaje ya no está en la caché del canal
        _store.GetHistorial(General).Should().NotContain(m => m.Id == mensaje.Id);
    }

    [Test]
    public async Task BorrarMensajeAsync_MensajeDeOtro_DevuelveErrorSinEmitir() {
        // Arrange: el mensaje es de Ana y Luis intenta borrarlo
        HubSimulado ana = CrearHub("conn-ana");
        HubSimulado luis = CrearHub("conn-luis");
        await ana.Hub.ConnectAsync("Ana");
        await luis.Hub.ConnectAsync("Luis");
        await ana.Hub.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act
        Result<bool, DomainError> resultado = await luis.Hub.BorrarMensajeAsync(mensaje.Id);

        // Assert: el borrado es definitivo, así que el rechazo tiene que
        // ser EXACTO — y el mensaje sigue en la caché
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("Solo puedes modificar tus propios mensajes");
        ObtenerListaEventos(luis.PorCanal, General, ChatHubEventos.MensajeBorrado).Should().BeEmpty();
        _store.GetHistorial(General).Should().Contain(m => m.Id == mensaje.Id);
    }

    [Test]
    public async Task EditarYBorrar_EscribenDirectamenteEnElRepositorio() {
        // Arrange: store CON repositorio mockeado — editar y borrar NO
        // pasan por la cola de insertados (write-behind), van DIRECTOS a
        // disco: una fila que aún no existe no se puede actualizar en esa
        // cola
        var repo = new Mock<IMensajesRepository>();
        repo.Setup(r => r.ActualizarAsync(It.IsAny<MensajeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repo.Setup(r => r.BorrarAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _store = new ChatStore(Options.Create(_config), repo.Object);

        (ChatHub ana, _, _) = CrearHub("conn-ana");
        await ana.ConnectAsync("Ana");
        await ana.SendAsync("Buenas a todos");
        MensajeDto mensaje = _store.GetHistorial(General).Last(m => m.Tipo == TipoMensaje.Normal);

        // Act 1: editar
        await ana.EditarMensajeAsync(mensaje.Id, "Buenas tardes a todos");

        // Assert 1: el UPDATE fue directo y con el mensaje editado
        repo.Verify(r => r.ActualizarAsync(
                It.Is<MensajeDto>(m => m.Id == mensaje.Id && m.Editado),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // Act 2: borrar
        await ana.BorrarMensajeAsync(mensaje.Id);

        // Assert 2: el DELETE también
        repo.Verify(r => r.BorrarAsync(mensaje.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    ///     Lista de eventos emitidos a un CANAL, FILTRADA por método. El filtro
    ///     evita el error clásico de confundir un MensajeNuevo con el evento que
    ///     se está probando.
    /// </summary>
    private static List<Envio> ObtenerListaEventos(
        Dictionary<string, List<Envio>> porCanal, string canal, string metodo) {
        return ObtenerLista(porCanal, canal).Where(e => e.Metodo == metodo).ToList();
    }
}
