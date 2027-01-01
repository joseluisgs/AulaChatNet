using AngleSharp.Html.Dom;
using AulaChatNet.Client.Blazor.Components.Services;
using AulaChatNet.Client.Blazor.Components.Shared;
using AulaChatNet.Shared.Comandos;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Errors;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace AulaChatNet.Client.Blazor.Components.Tests.Components;

/// <summary>
///     Pruebas de la caja de texto: validación local junto al campo, envío a la
///     store y la convención del proyecto — lo del CAMPO se pinta aquí (vacío, largo);
///     lo de CONEXIÓN va al flujo de mensajes como aviso. Y lo que empieza por
///     "/" se despacha al procesador de comandos (mismo parser que la terminal)
///     en lugar de ir al canal.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class CajaMensajeTests : BunitContext {
    private Mock<IProcesadorComandos> _procesador = null!;
    private StoreFalsa _store = null!;

    [SetUp]
    public void SetUp() {
        _store = StoreFalsa.Crear();
        _procesador = new Mock<IProcesadorComandos>();
        Services.AddSingleton(_store.Objeto);
        Services.AddSingleton(_procesador.Object);
        Services.AddSingleton(new ChatConfig {
            MensajeLongitudMaxima = 500
        });

        // Tras enviar, la caja devuelve el foco con JS puro (js/aulachat.js):
        // sin navegador no hay foco que dar, bUnit deja pasar esa llamada
        JSInterop.SetupVoid("aulachat.enfocar", _ => true);
    }

    [Test]
    public void Boton_Deshabilitado_CuandoElCampoEstaVacio() {
        // Arrange y act
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Assert: sin texto no hay nada que enviar
        cut.Find("button.caja-boton").HasAttribute("disabled").Should().BeTrue();
    }

    [Test]
    public void Escribir_HabilitaElBoton() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act
        cut.Find("input.caja-entrada").Input("hola");

        // Assert
        cut.Find("button.caja-boton").HasAttribute("disabled").Should().BeFalse();
    }

    [Test]
    public async Task EnviarTextoValido_LlamaALaStoreYBorraElCampo() {
        // Arrange
        _store.Mock.Setup(s => s.EnviarAsync("hola")).ReturnsAsync(true);
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input("hola");

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert: el mensaje salió y el campo queda limpio para el siguiente
        _store.Mock.Verify(s => s.EnviarAsync("hola"), Times.Once);
        ((IHtmlInputElement)cut.Find("input.caja-entrada")).Value.Should().BeEmpty();
        cut.FindAll(".caja-aviso").Should().BeEmpty();
    }

    [Test]
    public void EnviarVacio_NoLlamaALaStoreYSeAvisa() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act: se fuerza el envío igual (el botón ya vendrá deshabilitado)
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert
        _store.Mock.Verify(s => s.EnviarAsync(It.IsAny<string>()), Times.Never);
        cut.Find(".caja-aviso").TextContent.Should().Contain("no puede estar vacío");
    }

    [Test]
    public void EnviarDemasiadoLargo_NoLlamaALaStoreYSeAvisa() {
        // Arrange: la validación local es la MISMA que la del servidor
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input(new string('a', 501));

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert
        _store.Mock.Verify(s => s.EnviarAsync(It.IsAny<string>()), Times.Never);
        cut.Find(".caja-aviso").TextContent.Should().Contain("no puede superar los 500 caracteres");
    }

    [Test]
    public void SiFallaLaConexion_ElAvisoVaAlFlujoDeMensajes() {
        // Arrange: el campo está perfecto; lo que falla es la conexión
        _store.Mock.Setup(s => s.EnviarAsync("hola"))
            .ReturnsAsync(new ConnectionError("Sin conexión con el servidor"));
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input("hola");

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert: convención del proyecto — aviso en el flujo, campo sin error
        _store.Mock.Verify(s => s.Aviso("Sin conexión con el servidor"), Times.Once);
        cut.FindAll(".caja-aviso").Should().BeEmpty();
    }

    [Test]
    public async Task EnviarComando_LoDespachaAlProcesadorYNoAlCanal() {
        // Arrange: una línea con "/" es un COMANDO (parser de Shared), no un mensaje
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input("/canal daw");

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert: el comando salió hacia el procesador; al canal, ni hablar.
        // (Se captura la invocación y se afirma con BeOfType: los árboles de
        // expresión de Moq no admiten el operador "is" de los patrones)
        _procesador.Invocations.Should().HaveCount(1);
        _procesador.Invocations[0].Arguments[0]
            .Should().BeOfType<Comando.Canal>()
            .Which.Nombre.Should().Be("daw");
        _store.Mock.Verify(s => s.EnviarAsync(It.IsAny<string>()), Times.Never);
        ((IHtmlInputElement)cut.Find("input.caja-entrada")).Value.Should().BeEmpty();
    }

    [Test]
    public async Task ComandoDesconocido_NoSeEnviaAlCanal() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input("/magia");

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert: el parser lo tipa como desconocido y va al procesador,
        // que es quien lo comunica en el flujo (nunca como mensaje del canal)
        _procesador.Invocations.Should().HaveCount(1);
        _procesador.Invocations[0].Arguments[0]
            .Should().BeOfType<Comando.Desconocido>()
            .Which.Palabra.Should().Be("/magia");
        _store.Mock.Verify(s => s.EnviarAsync(It.IsAny<string>()), Times.Never);
    }

    #region Privado Tests

    [Test]
    public void PrivadoCompleto_MuestraElChipConElDestinatarioYLaNota() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act: con destino Y texto, la línea ya es un privado
        cut.Find("input.caja-entrada").Input("/privado Ana ¿nos vemos?");

        // Assert: el chip nombra a la persona y la nota avisa de lo importante
        cut.Find(".chip-privado").TextContent.Should().Contain("Ana");
        cut.Find(".caja-nota").TextContent.Should().Contain("no se guardan");
    }

    [Test]
    public void PrivadoSinDestino_TodaviaNoHayChip_SiSaleLaNota() {
        // Arrange: mientras se teclea el destino, aún no hay a quién nombrar,
        // pero el aviso de que no se guarda ya puede estar
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act
        cut.Find("input.caja-entrada").Input("/privado ");

        // Assert
        cut.FindAll(".chip-privado").Should().BeEmpty();
        cut.Find(".caja-nota").TextContent.Should().Contain("no se guardan");
    }

    [Test]
    public void LineaNormal_NoMuestraNadaDePrivado() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act: la charla normal no debe llevar ni chip ni nota
        cut.Find("input.caja-entrada").Input("buenas a todos");

        // Assert
        cut.FindAll(".chip-privado").Should().BeEmpty();
        cut.FindAll(".caja-nota").Should().BeEmpty();
    }

    [Test]
    public void ClicEnLaLista_PreRellenaLaLineaConElPrivado() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act: la lista de conectados pide escribirle a Luis
        _store.DestinatarioPrivado.OnNext("Luis");

        // Assert: queda puesto el comando, con el espacio final para seguir escribiendo
        ((IHtmlInputElement)cut.Find("input.caja-entrada")).Value.Should().Be("/privado Luis ");
        cut.Find(".chip-privado").TextContent.Should().Contain("Luis");
    }

    [Test]
    public void CerrarElChip_BorraLaLineaYVuelveElPlaceholder() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        _store.DestinatarioPrivado.OnNext("Luis");

        // Act
        cut.Find(".chip-cerrar").Click();

        // Assert
        cut.FindAll(".chip-privado").Should().BeEmpty();
        cut.FindAll(".caja-nota").Should().BeEmpty();
        ((IHtmlInputElement)cut.Find("input.caja-entrada")).Value.Should().BeEmpty();
    }

    [Test]
    public async Task EnviarPrivado_LoDespachaAlProcesadorYNoAlCanal() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        cut.Find("input.caja-entrada").Input("/privado Ana hola");

        // Act
        cut.Find("form").TriggerEvent("onsubmit", EventArgs.Empty);

        // Assert: mismo camino que cualquier otro comando del parser
        _procesador.Invocations.Should().HaveCount(1);
        _procesador.Invocations[0].Arguments[0]
            .Should().BeOfType<Comando.Privado>()
            .Which.Destinatario.Should().Be("Ana");
        _store.Mock.Verify(s => s.EnviarAsync(It.IsAny<string>()), Times.Never);

        // Y como la línea ya se fue, el chip y la nota desaparecen
        cut.FindAll(".chip-privado").Should().BeEmpty();
        cut.FindAll(".caja-nota").Should().BeEmpty();
    }

    #endregion

    #region Escritura Tests

    [Test]
    public void SinNadieEscribiendo_NoSePintaNada() {
        // Arrange: el sujeto arranca vacío (nadie escribiendo en el canal)
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act / Assert: la línea no debe ocupar un hueco en balde
        cut.FindAll(".caja-escribiendo").Should().BeEmpty();
    }

    [Test]
    public void AlguienEscribiendo_SePintaLaFraseConLosNombres() {
        // Arrange: la lista llega antes del render (el sujeto recuerda el último valor)
        _store.Escribiendo.OnNext(["Ana", "Bruno"]);

        // Act
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Assert: la frase viene de Shared, así que es literalmente el mismo
        // texto que pinta la terminal
        cut.Find(".caja-escribiendo").TextContent.Should()
            .Contain("Ana, Bruno están escribiendo...");
    }

    [Test]
    public void DejaDeEscribirse_LaLineaDesaparece() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();
        _store.Escribiendo.OnNext(["Ana"]);
        cut.Find(".caja-escribiendo").TextContent.Should().Contain("Ana");

        // Act: la store vacía la lista (llegó su mensaje o caducó su marca)
        _store.Escribiendo.OnNext([]);

        // Assert
        cut.FindAll(".caja-escribiendo").Should().BeEmpty();
    }

    [Test]
    public void Escribir_AvisaALaStoreDeQueSeEstaEscribiendo() {
        // Arrange
        IRenderedComponent<CajaMensaje> cut = Render<CajaMensaje>();

        // Act: una tecla del cuadro
        cut.Find("input.caja-entrada").Input("h");

        // Assert: una llamada por evento de oninput. El recorte a una señal
        // por segundo (Rx Sample) vive dentro de la store, no aquí
        _store.Mock.Verify(s => s.SenalarEscritura(), Times.Once);
    }

    #endregion
}
