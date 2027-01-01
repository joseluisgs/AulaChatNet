using AulaChatNet.Client.Blazor.Components.State;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Results;
using FluentAssertions;

namespace AulaChatNet.Client.Blazor.Components.Tests.State;

/// <summary>
///     Pruebas de la store de chat con el SERVIDOR CAÍDO: es el caso que más
///     duele en un aula, y el contrato que hay que blindar (los errores se
///     traducen a palabras de usuario; jamás sale el tipo de una excepción).
///     <remarks>
///         El servidor de prueba REAL (Kestrel en puerto aleatorio) vive en los tests
///         de la terminal; aquí lo que se prueba es el lado del cliente: qué devuelve
///         la store cuando no hay nadie al otro lado.
///     </remarks>
/// </summary>
public class ChatStoreTests {
    /// <summary>Puerto descartado: nadie escucha ahí, la conexión se rechaza al instante.</summary>
    private const string UrlMuerta = "http://127.0.0.1:59999/hubs/chat";

    private static ChatConfig Config() {
        return new ChatConfig {
            Canales = ["#general", "#daw"]
        };
    }

    [Test]
    public void EstadoInicial_EstaDesconectadoYSinSesion() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        EstadoConexion estado = Capturar(store.Estado);
        bool enSesion = Capturar(store.EnSesion);

        // Assert
        estado.Should().Be(EstadoConexion.Desconectado);
        enSesion.Should().BeFalse();
    }

    [Test]
    public void Canales_VieneDeLaConfiguracion() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        IReadOnlyList<string> canales = store.Canales;

        // Assert
        canales.Should().Equal("#general", "#daw");
    }

    [Test]
    public async Task ConectarAsync_SinServidor_DevuelveFalloDeRedSinTiposDeExcepcion() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.ConectarAsync("Ana", "#general");

        // Assert: un ConnectionError → el caller NO debe repreguntar el nick,
        // solo ofrecer reintento. Y en el mensaje: palabras de usuario.
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConnectionError>();
        fallo.Message.Should()
            .StartWith("No se pudo conectar con el servidor")
            .And.NotContain("Exception")
            .And.NotContain("HttpRequest");
    }

    [Test]
    public async Task ConectarAsync_SinServidor_NoDejaLaConexionEnganchada() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        await store.ConectarAsync("Ana", "#general");

        // Assert: vuelve a estar desconectado y sin sesión (nada de estados a medias)
        Capturar(store.Estado).Should().Be(EstadoConexion.Desconectado);
        Capturar(store.EnSesion).Should().BeFalse();
    }

    [Test]
    public async Task EnviarAsync_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.EnviarAsync("hola");

        // Assert: InvokeAsync LANZA con la conexión caída; la store lo
        // convierte a la hoja ConnectionError con mensaje de usuario
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
    }

    [Test]
    public async Task CambiarCanal_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.CambiarCanalAsync("#daw");

        // Assert
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
        Capturar(store.CanalActual).Should().BeNull("el canal no cambió sin conexión");
    }

    [Test]
    public async Task CambiarNick_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.CambiarNickAsync("Anita");

        // Assert
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
    }

    [Test]
    public async Task ReconectarAsync_SinSesionPrevia_DevuelveError() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.ReconectarAsync();

        // Assert: sin identidad no hay nada que re-registrar (y se le DICE al
        // usuario) — y como no es culpa de la red, NO es un ConnectionError
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<BusinessRuleError>();
        fallo.Message.Should().Be("No hay ninguna sesión previa para reconectar");
    }

    [Test]
    public async Task CerrarAsync_SinConexion_NoLanzaYNuncaDebeRomper() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Func<Task> act = async () => await store.CerrarAsync();

        // Assert: una salida ordenada jamás lanza excepción (ni con la caída puesta)
        await act.Should().NotThrowAsync();
        Capturar(store.Estado).Should().Be(EstadoConexion.Desconectado);
    }

    [Test]
    public void Aviso_EntraEnLaVistaComoMensajeDeSistema() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // El BehaviorSubject entrega el valor actual al suscribirse y sigue
        // vivo mientras la store exista: la suscripción acompaña al test
        IReadOnlyList<MensajeDto> vista = [];
        using IDisposable sub = store.Mensajes.Subscribe(mensajes => vista = mensajes);

        // Act
        store.Aviso("Se perdió la conexión con el servidor.");

        // Assert: el aviso del cliente se pinta EXACTAMENTE igual que uno
        // del servidor: por eso la UI no necesita distinguirlos
        vista.Should().HaveCount(1);
        vista[0].Tipo.Should().Be(TipoMensaje.Sistema);
        vista[0].Texto.Should().Be("Se perdió la conexión con el servidor.");
    }

    [Test]
    public void Aviso_AcumulaDetrasDeLoQueYaHabia() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // La store REEMPLAZA la vista en cada cambio (como hace con los
        // componentes): la suscripción guarda el último valor
        IReadOnlyList<MensajeDto> vista = [];
        using IDisposable sub = store.Mensajes.Subscribe(mensajes => vista = mensajes);

        // Act
        store.Aviso("primer aviso");
        store.Aviso("segundo aviso");

        // Assert
        vista.Should().HaveCount(2);
        vista[1].Texto.Should().Be("segundo aviso");
    }

    [Test]
    public void PrepararPrivado_EmiteElDestinatarioElegido() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act: un clic en la lista de conectados pide escribirle a Luis
        store.PrepararPrivado("Luis");

        // Assert
        Capturar(store.DestinatarioPrivado).Should().Be("Luis");
    }

    [Test]
    public void PrepararPrivado_ElValorInicialEsNuloParaNoTocarLaCaja() {
        // Arrange: el sujeto arranca vacío, y así debe seguir al principio:
        // la caja de texto no debe rellenarse sola nada más abrir la página
        using var store = new ChatStore(UrlMuerta, Config());

        // Act y assert
        Capturar(store.DestinatarioPrivado).Should().BeNull();
    }

    [Test]
    public async Task CerrarAsync_CierraElPrivadoQueHubieraAbierto() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());
        store.PrepararPrivado("Luis");

        // Act: salir del chat (o que otra persona use este navegador)
        await store.CerrarAsync();

        // Assert: nadie debe empezar escribiéndole al que se fue
        Capturar(store.DestinatarioPrivado).Should().BeNull();
    }

    [Test]
    public async Task EnviarPrivado_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.EnviarPrivadoAsync("Luis", "hola");

        // Assert: palabras de usuario, jamás el tipo de la excepción
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
    }

    // ── Ayudantes ──

    /// <summary>
    ///     Comprueba que el resultado es UN FALLO DE RED y devuelve su mensaje:
    ///     es el caso que más se repite en esta suite (servidor caído). Primero
    ///     se extrae la hoja con pattern matching —un union tiene un solo tipo
    ///     en tiempo de ejecución, así que <c>BeOfType</c> no valdría sobre él—
    ///     y después ya se puede asertar sobre el tipo concreto.
    /// </summary>
    /// <param name="resultado">Resultado devuelto por la store.</param>
    /// <returns>El mensaje en español del <c>ConnectionError</c>.</returns>
    private static string FalloDeRed(Result<bool, DomainError> resultado) {
        if (resultado is not DomainError fallo) {
            throw new InvalidOperationException("Se esperaba un fallo de red, pero la operación salió bien");
        }

        fallo.Should().BeOfType<ConnectionError>();
        return fallo.Message;
    }

    /// <summary>Lee el valor ACTUAL de un observable (el BehaviorSubject lo guarda).</summary>
    private static T Capturar<T>(IObservable<T> fuente) {
        var valor = default(T)!;
        bool entrego = false;

        using IDisposable sub = fuente.Subscribe(v => {
            valor = v;
            entrego = true;
        });

        // El BehaviorSubject SIEMPRE entrega al suscribirse: si no lo hizo,
        // el test falla aquí y no se entiende "a medias" más adelante
        entrego.Should().BeTrue();

        return valor;
    }

    #region Menciones Tests

    [Test]
    public void MencionesNoVistas_AlCrearLaStore_EmpiezaEnCero() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        int contador = Capturar(store.MencionesNoVistas);

        // Assert: sin sesión no puede haber nadie que te nombre
        contador.Should().Be(0);
    }

    [Test]
    public void UltimaMencion_AlCrearLaStore_EsNula() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        MencionDto? mencion = Capturar(store.UltimaMencion);

        // Assert: null = "ninguna esta sesión" — el componente del badge lo
        // ignora y no pide parpadeo al navegador
        mencion.Should().BeNull();
    }

    [Test]
    public void MarcarMencionesVistas_Llamarlo_ElContadorQuedaEnCero() {
        // Arrange: el contador crece con el evento del servidor (MencionRecibida);
        // aquí se prueba el APAGADO, que es lo que hace el clic del badge
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        store.MarcarMencionesVistas();

        // Assert
        Capturar(store.MencionesNoVistas).Should().Be(0);
    }

    #endregion

    #region Paginación Tests

    [Test]
    public void HayAnteriores_AlCrearLaStore_EmpiezaEnTrue() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        bool hay = Capturar(store.HayAnteriores);

        // Assert: optimismo inicial: el botón se muestra, y el servidor
        // dirá con su página vacía si en realidad no quedaba nada más
        hay.Should().BeTrue();
    }

    [Test]
    public async Task CargarAnteriores_SinVistaNoHaceNada() {
        // Arrange: la vista empieza vacía y sin cursor no hay dónde mirar
        using var store = new ChatStore(UrlMuerta, Config());

        // Act: no debe lanzar ni tocar el estado
        await store.CargarAnterioresAsync();

        // Assert
        Capturar(store.HayAnteriores).Should().BeTrue();
    }

    [Test]
    public async Task CargarAnteriores_ConElServidorCaido_NoLanzaYNodejaElEstadoUtil() {
        // Arrange: un aviso local llena la vista, para que el método
        // llegue hasta la invocación (y ahí la conexión muerta revienta)
        using var store = new ChatStore(UrlMuerta, Config());
        store.Aviso("algo pasó");

        // Act: un clic de botón o un scroll NUNCA deben lanzar al navegador
        await store.CargarAnterioresAsync();

        // Assert: la llamada se tragó el fallo y NO apagó el botón: la
        // siguiente tentativa reintentará en cuanto vuelva la conexión
        Capturar(store.HayAnteriores).Should().BeTrue();
    }

    #endregion

    #region Editar y borrar Tests

    [Test]
    public async Task EditarMensajeAsync_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act: InvokeAsync LANZA con la conexión caída; la store lo
        // convierte a la hoja ConnectionError con mensaje de usuario
        Result<bool, DomainError> resultado = await store.EditarMensajeAsync(Guid.NewGuid(), "Texto nuevo");

        // Assert
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
    }

    [Test]
    public async Task BorrarMensajeAsync_SinConexion_DevuelveErrorDeUsuario() {
        // Arrange
        using var store = new ChatStore(UrlMuerta, Config());

        // Act
        Result<bool, DomainError> resultado = await store.BorrarMensajeAsync(Guid.NewGuid());

        // Assert
        FalloDeRed(resultado).Should().Be("Sin conexión con el servidor");
    }

    [Test]
    public void VistaNick_AlCrearLaStore_EsNulo() {
        // Arrange: el nick llega con el alta; antes, el procesador de
        // comandos no tiene a quién buscar mensajes propios
        using var store = new ChatStore(UrlMuerta, Config());

        // Act y assert
        store.VistaNick.Should().BeNull();
    }

    #endregion
}
