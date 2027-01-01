using System.Reactive.Subjects;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Constantes;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Helpers;
using AulaChatNet.Shared.Results;
using Microsoft.AspNetCore.SignalR.Client;

namespace AulaChatNet.Client.Terminal.Servicios;

/// <summary>
///     Conexión al ChatHub envuelta en una capa reactiva (patrón store estilo
///     NotificationStore de Blazor): los eventos de SignalR alimentan
///     <c>BehaviorSubject</c> que los clientes consumen como <c>IObservable</c>.
///     <remarks>
///         Estado reactivo que expone:
///         <list type="bullet">
///             <item>
///                 <see cref="Mensajes" /> → la vista del canal actual: se REEMPLAZA con
///                 el historial al entrar/cambiar de canal y se AÑADE con cada MensajeNuevo.
///             </item>
///             <item>
///                 <see cref="Privados" />: los mensajes privados, que solo SE AÑADEN
///                 y nunca se reemplazan, porque el servidor no guarda ninguno.
///             </item>
///             <item><see cref="Usuarios" /> → conectados del canal actual.</item>
///             <item>
///                 <see cref="Estadisticas" /> → total de conectados y reparto por SALA
///                 (evento global: la línea de estado sabe cuánta gente hay y dónde).
///             </item>
///             <item><see cref="CanalActual" /> → canal canónico en el que estamos.</item>
///             <item><see cref="Estado" /> → punto de la cabecera (conectado/reconectando/...).</item>
///         </list>
///         No se usan bloqueos: los eventos de SignalR llegan SERIALIZADOS por
///         conexión (una invocación detrás de otra), por lo que los OnNext son
///         secuenciales. Documentarlo es parte de lo que se enseña aquí.
///         Los nombres de evento NO se escriben "a pelo": vienen de
///         <see cref="ChatHubEventos" />, la misma fuente que usa el servidor.
///     </remarks>
/// </summary>
public class ClienteChat : IDisposable {
    /// <summary>
    ///     Error devuelto al invocar el hub con la conexión caída. Es un
    ///     <c>ConnectionError</c> —la misma hoja que fabrica el traductor de
    ///     excepciones— para que el llamador lo trate igual que cualquier otro
    ///     fallo de red, sin mirar textos.
    /// </summary>
    private static readonly ConnectionError ErrorSinConexion = new("Sin conexión con el servidor");

    private readonly BehaviorSubject<string?> _canalActual = new(null);
    private readonly HubConnection _conexion;
    private readonly ChatConfig _config;
    private readonly BehaviorSubject<EstadisticasDto> _estadisticas = new(new EstadisticasDto(0, []));
    private readonly BehaviorSubject<EstadoConexion> _estado = new(EstadoConexion.Desconectado);

    private readonly BehaviorSubject<IReadOnlyList<MensajeDto>> _mensajes = new([]);
    private readonly BehaviorSubject<IReadOnlyList<MensajePrivadoDto>> _privados = new([]);

    // Reacciones por mensaje: el servidor manda el estado COMPLETO de cada
    // mensaje, así que aquí solo se REEMPLAZA la entrada que cambia. La
    // clave es el Id del mensaje (GUID), el mismo que identifica la fila
    private readonly BehaviorSubject<IReadOnlyDictionary<Guid, ReaccionesMensajeDto>> _reacciones =
        new(new Dictionary<Guid, ReaccionesMensajeDto>());

    // "Está escribiendo...": por un lado QUIÉN (con caducidad sola, dentro
    // del seguimiento) y por otro el muestreo de las TECLAS propias, que
    // convierte cada pulsación en como mucho una señal por segundo
    private readonly SeguimientoEscritura _seguimiento = new();
    private readonly SenalEscritura _senalEscritura;
    private readonly BehaviorSubject<IReadOnlyList<UsuarioConectadoDto>> _usuarios = new([]);

    // true mientras la conexión se cierra A PROPÓSITO (salida ordenada o
    // registro rechazado): el evento Closed salta también en esos casos y
    // no queremos un aviso de "conexión perdida" cuando la perdimos nosotros.
    // Ojo: SignalR invoca Closed de forma ASÍNCRONA, a veces DESPUÉS de que
    // StopAsync devuelva, así que el flag NO se resetea al cerrar — solo lo
    // hace ConectarAsync/ReconectarAsync al empezar la siguiente conexión.
    // Si no, el cierre tardío se encontraría el flag ya en false (aviso
    // fantasma justo después de un rechazo de nick).
    private bool _cierreIntencionado;

    // Último nick y canal con los que se logró registrar: la reconexión los
    // reutiliza para volver a darse de alta sin volver a preguntar al usuario
    private string? _usuarioActual;

    /// <summary>
    ///     Crea el cliente y prepara la conexión (aún NO conectada: eso es
    ///     <see cref="ConectarAsync" />).
    /// </summary>
    /// <param name="urlHub">URL completa del hub (p. ej. http://localhost:5030/hubs/chat).</param>
    /// <param name="config">ChatConfig compartido (canales y límites).</param>
    public ClienteChat(string urlHub, ChatConfig config) {
        _config = config;

        _conexion = new HubConnectionBuilder()
            .WithUrl(urlHub)
            // Reconexión automática de SignalR: reintenta a los 0, 2, 10 y
            // 30 segundos; si se rinde, se dispara Closed y lo notificamos
            .WithAutomaticReconnect()
            .Build();

        // ── Eventos del servidor → estado reactivo local ──
        _conexion.On<MensajeDto>(ChatHubEventos.MensajeNuevo, mensaje => {
            // La vista del canal = historial recibido + mensajes que llegan
            _mensajes.OnNext([.. _mensajes.Value, mensaje]);

            // Quien acaba de mandar un mensaje ya no "está escribiendo": se
            // le apaga al instante en vez de esperar a la caducidad (en un
            // mensaje de sistema el nombre es el de la casa y no pinta nada)
            _seguimiento.Quitar(mensaje.Usuario);
        });

        // Privados: SOLO llegan a los dos implicados (el servidor los emite a
        // dos conexiones concretas, nunca al grupo). Se añaden a SU propia
        // lista y no a la del canal, de modo que el historial de la sala
        // jamás los contiene — ni hoy ni cuando se cargue del disco.
        _conexion.On<MensajePrivadoDto>(ChatHubEventos.PrivadoRecibido, privado => {
            _privados.OnNext([.. _privados.Value, privado]);
            _seguimiento.Quitar(privado.Emisor);
        });

        // "Está escribiendo...": viene SOLO el nombre de quien escribe (este
        // evento jamás lleva texto) y solo si no eres tú (OthersInGroup)
        _conexion.On<string>(ChatHubEventos.Escribiendo, usuario => _seguimiento.Senalar(usuario));

        _conexion.On<IReadOnlyList<UsuarioConectadoDto>>(
            ChatHubEventos.ListaUsuariosActualizada, lista => _usuarios.OnNext(lista));

        // Estadísticas GLOBALES (total y por sala): llegan a todos los clientes
        // cada vez que alguien entra, sale o cambia de canal
        _conexion.On<EstadisticasDto>(
            ChatHubEventos.EstadisticasActualizadas, est => _estadisticas.OnNext(est));

        _conexion.On<IReadOnlyList<MensajeDto>>(ChatHubEventos.HistorialRecibido, historial => {
            // El historial REEMPLAZA la vista: así no se mezclan canales
            _mensajes.OnNext(historial);

            // Con él se vacía también el seguimiento: nadie de la sala
            // anterior debe asomar en la nueva ni un instante
            _seguimiento.Limpiar();

            // Y las reacciones también: el snapshot del nuevo canal llegará
            // acto seguido por su propio evento y rellenará el mapa de cero
            _reacciones.OnNext(new Dictionary<Guid, ReaccionesMensajeDto>());
        });

        // Reacciones de UN mensaje: estado COMPLETO que manda el servidor —
        // aquí solo se reemplaza la entrada de ese mensaje, o se borra si la
        // lista llega vacía (alguien quitó la última reacción)
        _conexion.On<ReaccionesMensajeDto>(ChatHubEventos.ReaccionActualizada, estado => {
            var nuevas = new Dictionary<Guid, ReaccionesMensajeDto>(_reacciones.Value);

            if (estado.Reacciones.Count == 0) {
                nuevas.Remove(estado.IdMensaje);
            } else {
                nuevas[estado.IdMensaje] = estado;
            }

            _reacciones.OnNext(nuevas);
        });

        // Snapshot al entrar o cambiar de canal: REEMPLAZA el mapa entero,
        // para que no sobreviva ningún chip del canal anterior
        _conexion.On<IReadOnlyList<ReaccionesMensajeDto>>(
            ChatHubEventos.ReaccionesRecibidas, lista => {
                var nuevas = new Dictionary<Guid, ReaccionesMensajeDto>();

                foreach (ReaccionesMensajeDto estado in lista) {
                    nuevas[estado.IdMensaje] = estado;
                }

                _reacciones.OnNext(nuevas);
            });

        // Un mensaje del canal ha cambiado de texto (Fase 4.4): llega el
        // mensaje COMPLETO con su Id, así que la vista solo SUSTITUYE la
        // fila que coincide — misma posición, mismo orden, texto nuevo y
        // marca de editado. Si el Id no está en la vista (una página que
        // aún no se pidió), no hay nada que tocar: la próxima carga traerá
        // el texto ya editado, porque el servidor solo guarda uno.
        _conexion.On<MensajeDto>(ChatHubEventos.MensajeEditado, editado => {
            IReadOnlyList<MensajeDto> vista = _mensajes.Value;

            if (!vista.Any(m => m.Id == editado.Id)) {
                return;
            }

            _mensajes.OnNext([.. vista.Select(m => m.Id == editado.Id ? editado : m)]);
        });

        // Un mensaje del canal se ha borrado: solo hace falta el Id.
        // Quitarlo de la vista, y también SUS chips del mapa de reacciones:
        // sin mensaje que los muestre, el mapa los retendría en contra de
        // su dueño (mismo criterio con el que el servidor los libera)
        _conexion.On<Guid>(ChatHubEventos.MensajeBorrado, idBorrado => {
            _mensajes.OnNext([.. _mensajes.Value.Where(m => m.Id != idBorrado)]);

            var chips = new Dictionary<Guid, ReaccionesMensajeDto>(_reacciones.Value);

            if (chips.Remove(idBorrado)) {
                _reacciones.OnNext(chips);
            }
        });

        // ── Ciclo de vida de la conexión → punto de estado de la cabecera ──
        _conexion.Reconnecting += _ => {
            _estado.OnNext(EstadoConexion.Reconectando);
            return Task.CompletedTask;
        };

        // Reconexión automática de SignalR: el transporte vuelve solo, pero
        // el ALTA en el servidor no (ver ReenviarAltaAsync)
        _conexion.Reconnected += _ => ReenviarAltaAsync();

        _conexion.Closed += _ => {
            _estado.OnNext(EstadoConexion.Desconectado);

            // Aviso solo cuando la caída NO la pedimos nosotros: así el
            // modo tubería (que no tiene cabecera) también se entera
            if (!_cierreIntencionado) {
                AvisoLocal("Se perdió la conexión con el servidor.");
            }

            return Task.CompletedTask;
        };

        // Muestreo de las teclas propias: Sample emite como mucho una vez
        // por segundo mientras se escriba (ver SenalEscritura). Se crea aquí
        // porque necesita el método que habla con el hub
        _senalEscritura = new SenalEscritura(EnviarSenalEscribiendoAsync);
    }

    // ── Observables (para suscribirse) ──

    /// <summary>Vista actual del canal: historial + mensajes en vivo.</summary>
    public IObservable<IReadOnlyList<MensajeDto>> Mensajes => _mensajes;

    /// <summary>
    ///     Reacciones por mensaje del canal actual (clave: Id del mensaje). Se
    ///     repinta desde el valor —igual que el resto de la TUI— y el chip de un
    ///     mensaje que ya no está en pantalla simplemente no se pinta.
    /// </summary>
    public IObservable<IReadOnlyDictionary<Guid, ReaccionesMensajeDto>> Reacciones => _reacciones;

    /// <summary>
    ///     Privados recibidos y enviados: viven SOLO en este cliente, porque el
    ///     servidor no los guarda. Por eso no hay evento de "historial de
    ///     privados": lo que ves es todo lo que hay.
    /// </summary>
    public IObservable<IReadOnlyList<MensajePrivadoDto>> Privados => _privados;

    /// <summary>Conectados del canal actual.</summary>
    public IObservable<IReadOnlyList<UsuarioConectadoDto>> Usuarios => _usuarios;

    /// <summary>Total de conectados y reparto por sala (evento global).</summary>
    public IObservable<EstadisticasDto> Estadisticas => _estadisticas;

    /// <summary>Canal canónico en el que estamos (null hasta conectar).</summary>
    public IObservable<string?> CanalActual => _canalActual;

    /// <summary>Estado de la conexión para pintar el punto de la cabecera.</summary>
    public IObservable<EstadoConexion> Estado => _estado;

    // ── Valores actuales (el bucle de la TUI los lee sin suscribirse) ──

    /// <summary>Último valor de la vista de mensajes (BehaviorSubject lo guarda).</summary>
    public IReadOnlyList<MensajeDto> VistaMensajes => _mensajes.Value;

    /// <summary>Último valor de las reacciones por mensaje (lo lee el pintado de filas).</summary>
    public IReadOnlyDictionary<Guid, ReaccionesMensajeDto> VistaReacciones => _reacciones.Value;

    /// <summary>Último valor de la vista de privados.</summary>
    public IReadOnlyList<MensajePrivadoDto> VistaPrivados => _privados.Value;

    /// <summary>Último valor de la lista de conectados.</summary>
    public IReadOnlyList<UsuarioConectadoDto> VistaUsuarios => _usuarios.Value;

    /// <summary>
    ///     Personas del canal que están escribiendo AHORA (la caducidad la
    ///     resuelve solo el seguimiento). A diferencia de los demás estados,
    ///     la terminal NO se suscribe a esto: lee el valor en cada repintado del
    ///     lienzo, y en modo tubería ni siquiera se pinta.
    /// </summary>
    public IReadOnlyList<string> VistaEscribiendo => _seguimiento.Vista;

    /// <summary>Último valor de las estadísticas (total y por sala).</summary>
    public EstadisticasDto EstadisticasActuales => _estadisticas.Value;

    /// <summary>Último valor del canal actual.</summary>
    public string? Canal => _canalActual.Value;

    /// <summary>Último valor del estado de conexión.</summary>
    public EstadoConexion EstadoValor => _estado.Value;

    /// <summary>Canales disponibles (de la configuración compartida).</summary>
    public IReadOnlyList<string> Canales => _config.Canales;

    /// <summary>Libera los observables y la conexión SignalR.</summary>
    public void Dispose() {
        _mensajes.Dispose();
        _privados.Dispose();
        _usuarios.Dispose();
        _estadisticas.Dispose();
        _canalActual.Dispose();
        _estado.Dispose();
        _reacciones.Dispose();

        // El seguimiento de escritura también: su latido de caducidad vive
        // en un temporizador que debe pararse con la store
        _senalEscritura.Dispose();
        _seguimiento.Dispose();

        // DisposeAsync en segundo plano: estamos saliendo y no queremos
        // bloquear el hilo principal en el Dispose
        _ = _conexion.DisposeAsync();
    }

    // ── Métodos (los mismos que expone el hub) ──

    /// <summary>
    ///     Abre la conexión y da de alta al usuario en un canal.
    /// </summary>
    /// <param name="usuario">Nombre (ya validado localmente por el llamador).</param>
    /// <param name="canal">Canal (ya validado localmente por el llamador).</param>
    /// <returns>
    ///     <c>true</c> si todo fue bien; si no, el error tipado —
    ///     <see cref="ConnectionError" /> si ni se pudo alcanzar el servidor y
    ///     la hoja que mandó el servidor si respondió y rechazó el alta (p. ej.
    ///     <see cref="ConflictError" /> con el nick en uso). De ese TIPO depende
    ///     que se repregunte el nick o no: la culpa de un
    ///     <see cref="ConnectionError" /> no la tiene el nombre.
    /// </returns>
    public async Task<Result<bool, DomainError>> ConectarAsync(string usuario, string canal) {
        try {
            // Aquí se "despierta" el flag de cierre intencionado: el Closed
            // tardío de un intento anterior (rechazo o salida) ya no debe
            // confundirse con una caída inesperada de ESTA conexión
            _cierreIntencionado = false;
            _estado.OnNext(EstadoConexion.Conectando);
            await _conexion.StartAsync();
        } catch (Exception ex) {
            // No hay servidor, hay un firewall... el ALTA ni se intenta, y el
            // mensaje se traduce a palabras de usuario (nunca "HttpRequestException")
            _estado.OnNext(EstadoConexion.Desconectado);

            return new ConnectionError(
                $"No se pudo conectar con el servidor: {MensajesError.DescripcionDe(ex)}");
        }

        Result<bool, DomainError> resultado = await _conexion.InvokeAsync<Result<bool, DomainError>>(
            ChatHubMetodos.Conectar, usuario, canal);

        if (resultado is DomainError error) {
            // El servidor respondió y rechazó el alta (p. ej. nombre en uso):
            // cerramos para que el llamador pueda preguntar de nuevo sin
            // estados colgados. El cierre es NUESTRO, así que Closed no
            // avisa — y como ese evento puede llegar DESPUÉS de que StopAsync
            // devuelva, el flag NO se resetea aquí (lo hará la próxima
            // llamada a ConectarAsync): así no hay aviso fantasma.
            _estado.OnNext(EstadoConexion.Desconectado);
            _cierreIntencionado = true;
            await _conexion.StopAsync();

            return error;
        }

        // Identidad de cara a la reconexión: con estos dos valores basta
        // para volver a darse de alta si la conexión se cae (ver ReenviarAlta)
        _usuarioActual = usuario;
        _canalActual.OnNext(_config.EncontrarCanal(canal));
        _estado.OnNext(EstadoConexion.Conectado);

        return true;
    }

    /// <summary>
    ///     Difunde un mensaje al canal actual.
    /// </summary>
    /// <param name="texto">Texto ya recortado.</param>
    /// <returns>
    ///     <c>true</c> si salió; la hoja de error del servidor
    ///     (<see cref="ValidationError" />, <see cref="BusinessRuleError" />...) o
    ///     un <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> EnviarAsync(string texto) {
        try {
            Result<bool, DomainError> resultado = await _conexion
                .InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Enviar, texto);

            // El mensaje salió: se corta la señal de escritura de la ventana
            // en curso (si no, llegaría un instante después y repondría al
            // autor en la lista de "escribiendo" con el mensaje ya en pantalla)
            if (resultado is bool) {
                _senalEscritura.Envio();
            }

            return resultado;
        } catch (Exception) {
            // Conexión caída: InvokeAsync LANZA en vez de devolver el error
            // del servidor, así que lo convertimos al mismo patrón Result
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Avisa de que el usuario local está escribiendo. Cada tecla pasa por
    ///     aquí, pero el muestreo de Rx (ver <see cref="SenalEscritura" />) hace
    ///     que salga COMO MUCHO una señal por segundo: jamás una por pulsación.
    /// </summary>
    public void SenalarEscritura() {
        _senalEscritura.Tecla();
    }

    /// <summary>
    ///     Manda la señal de escritura al hub, en segundo plano y en silencio:
    ///     es un aviso ornamental, no una operación con resultado que notificar.
    ///     Si no hay conexión, no pasa nada — la próxima tecla lo reintentará.
    /// </summary>
    private async Task EnviarSenalEscribiendoAsync() {
        // Solo con la conexión en verde: mientras se reconecta, la señal no
        // tiene dónde llegar
        if (EstadoValor != EstadoConexion.Conectado) {
            return;
        }

        try {
            await _conexion.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Escribiendo);
        } catch (Exception) {
            // La conexión se cayó justo entre la comprobación y la llamada
        }
    }

    /// <summary>
    ///     Envía un mensaje privado a UNA persona del canal actual. El eco del
    ///     propio mensaje vuelve por el evento <c>PrivadoRecibido</c>: la vista
    ///     se pinta SOLO desde ahí, igual que con los mensajes del canal, para
    ///     que los dos casos sigan el mismo camino.
    /// </summary>
    /// <param name="destinatario">Nombre de quien lo recibe (validado por el llamador).</param>
    /// <param name="texto">Texto ya recortado.</param>
    /// <returns>
    ///     <c>true</c> si salió; la hoja de error del servidor (destinatario
    ///     inexistente, cuota, texto inválido...) o un
    ///     <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> EnviarPrivadoAsync(string destinatario, string texto) {
        try {
            Result<bool, DomainError> resultado = await _conexion.InvokeAsync<Result<bool, DomainError>>(
                ChatHubMetodos.EnviarPrivado, destinatario, texto);

            // Mismo corte de señal que un mensaje normal: el privado salió
            if (resultado is bool) {
                _senalEscritura.Envio();
            }

            return resultado;
        } catch (Exception) {
            // Mismo traductor que EnviarAsync: sin conexión, error en español
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Alterna una reacción sobre un mensaje del canal actual. El eco vuelve
    ///     por el evento <c>ReaccionActualizada</c>: la vista se pinta SOLO
    ///     desde ahí, igual que con los mensajes — el cliente no calcula nada.
    /// </summary>
    /// <param name="idMensaje">Mensaje a reaccionar.</param>
    /// <param name="emoji">Emoji YA validado contra la lista cerrada por el llamador (el servidor vuelve a validar).</param>
    /// <returns>
    ///     <c>true</c> si el alterna salió; la hoja de error correspondiente o
    ///     un <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> ReaccionarAsync(Guid idMensaje, string emoji) {
        try {
            return await _conexion.InvokeAsync<Result<bool, DomainError>>(
                ChatHubMetodos.Reaccionar, idMensaje, emoji);
        } catch (Exception) {
            // Mismo traductor que EnviarAsync: sin conexión, error en español
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Edita el texto de UN mensaje propio del canal actual (Fase 4.4). El
    ///     eco vuelve por el evento <c>MensajeEditado</c> con el mensaje
    ///     completo: la vista se pinta SOLO desde ahí — igual que con los
    ///     mensajes y las reacciones, el cliente no calcula nada.
    /// </summary>
    /// <param name="idMensaje">Mensaje a editar (el de tu último mensaje propio del canal).</param>
    /// <param name="texto">Nuevo texto ya recortado.</param>
    /// <returns>
    ///     <c>true</c> si la edición salió; la hoja de error correspondiente o
    ///     un <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> EditarAsync(Guid idMensaje, string texto) {
        try {
            return await _conexion.InvokeAsync<Result<bool, DomainError>>(
                ChatHubMetodos.Editar, idMensaje, texto);
        } catch (Exception) {
            // Mismo traductor que EnviarAsync: sin conexión, error en español
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Borra UN mensaje propio del canal actual (Fase 4.4). El eco vuelve
    ///     por el evento <c>MensajeBorrado</c> con solo el Id: cada cliente
    ///     quita la fila si la tiene, y el borrado es definitivo.
    /// </summary>
    /// <param name="idMensaje">Mensaje a borrar (el de tu último mensaje propio del canal).</param>
    /// <returns>
    ///     <c>true</c> si se borró; la hoja de error correspondiente o un
    ///     <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> BorrarAsync(Guid idMensaje) {
        try {
            return await _conexion.InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.Borrar, idMensaje);
        } catch (Exception) {
            // Mismo traductor que EnviarAsync: sin conexión, error en español
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Cambia al canal dado; el historial del nuevo canal llegará después
    ///     por el evento HistorialRecibido y reemplazará la vista.
    /// </summary>
    /// <param name="canal">Canal de destino (se valida localmente antes).</param>
    /// <returns>
    ///     <c>true</c> si el cambio fue correcto; la hoja de error del servidor
    ///     o un <see cref="ConnectionError" /> si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> CambiarCanalAsync(string canal) {
        try {
            Result<bool, DomainError> resultado = await _conexion
                .InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.CambiarCanal, canal);

            if (resultado is bool) {
                _canalActual.OnNext(_config.EncontrarCanal(canal));
            }

            return resultado;
        } catch (Exception) {
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Cambia el nombre en caliente dentro del canal actual.
    /// </summary>
    /// <param name="nuevoNick">Nuevo nombre (ya validado localmente).</param>
    /// <returns>
    ///     <c>true</c> si el cambio fue correcto; la hoja de error del servidor
    ///     (nick en uso, nombre inválido...) o un <see cref="ConnectionError" />
    ///     si la conexión estaba caída.
    /// </returns>
    public async Task<Result<bool, DomainError>> CambiarNickAsync(string nuevoNick) {
        try {
            Result<bool, DomainError> resultado = await _conexion
                .InvokeAsync<Result<bool, DomainError>>(ChatHubMetodos.CambiarNick, nuevoNick);

            if (resultado is bool) {
                _usuarioActual = nuevoNick; // la reconexión usará el nick nuevo
            }

            return resultado;
        } catch (Exception) {
            return ErrorSinConexion;
        }
    }

    /// <summary>
    ///     Consulta los conectados de CUALQUIER canal: el servidor responde SOLO
    ///     a este cliente (no difunde nada), igual que un GET de una API.
    /// </summary>
    /// <param name="canal">Canal a consultar (ya validado por el llamador).</param>
    /// <returns>La lista de esa sala, o null si el servidor no conoce el canal o no hay conexión.</returns>
    public async Task<IReadOnlyList<UsuarioConectadoDto>?> ObtenerUsuariosAsync(string canal) {
        try {
            return await _conexion.InvokeAsync<IReadOnlyList<UsuarioConectadoDto>?>(
                ChatHubMetodos.ObtenerUsuarios, canal);
        } catch (Exception) {
            // null también significa "no pude consultar": el que lo pinta
            // usa un mensaje que vale para ambos casos
            return null;
        }
    }

    /// <summary>
    ///     Tras una reconexión automática de SignalR: el transporte vuelve SOLO,
    ///     pero el ALTA no. Al caer, el servidor ya ejecutó OnDisconnectedAsync
    ///     (nos dio de baja y nos quitó del grupo del canal), y la conexión
    ///     nueva tiene OTRO ConnectionId que no está en ningún grupo. Sin este
    ///     paso, el cliente quedaría de escayola: la cabecera dice "conectado"
    ///     pero nadie nos ve y a nosotros no nos llega nada.
    /// </summary>
    private async Task ReenviarAltaAsync() {
        _estado.OnNext(EstadoConexion.Conectado);

        // Aún no hay identidad (la conexión se cayó antes del primer alta):
        // no hay nada que re-registrar
        if (_usuarioActual is null || _canalActual.Value is null) {
            return;
        }

        try {
            Result<bool, DomainError> resultado = await _conexion.InvokeAsync<Result<bool, DomainError>>(
                ChatHubMetodos.Conectar, _usuarioActual, _canalActual.Value);

            // El servidor re-registra y RE-ENVÍA historial, lista y
            // estadísticas; este aviso solo confirma el alta local
            AvisoLocal(resultado switch {
                bool => $"Reconectado: vuelto a entrar en {_canalActual.Value} como {_usuarioActual}.",
                DomainError error => $"No pude volver a registrar la sesión: {error.Message}"
            });
        } catch (Exception) {
            // Se cayó otra vez mientras re-registrábamos: el bucle de la
            // conexión ya se encarga de reconectar (Reconnecting/Reconnected)
        }
    }

    /// <summary>
    ///     Reconexión MANUAL para cuando la automática se ha agotado (Closed):
    ///     vuelve a arrancar el transporte y a dar de alta al usuario con el
    ///     nick y el canal de la sesión actual, sin reiniciar el programa.
    /// </summary>
    /// <returns>
    ///     <c>true</c> si se volvió a entrar; si no, la hoja que explica el
    ///     motivo —<see cref="BusinessRuleError" /> si no hay sesión previa,
    ///     el error del servidor si rechazó el alta o un
    ///     <see cref="ConnectionError" /> si no hubo red.
    /// </returns>
    public async Task<Result<bool, DomainError>> ReconectarAsync() {
        if (_usuarioActual is null || _canalActual.Value is null) {
            return new BusinessRuleError("No hay ninguna sesión previa para reconectar");
        }

        try {
            _cierreIntencionado = false;
            _estado.OnNext(EstadoConexion.Conectando);
            await _conexion.StartAsync();

            Result<bool, DomainError> resultado = await _conexion.InvokeAsync<Result<bool, DomainError>>(
                ChatHubMetodos.Conectar, _usuarioActual, _canalActual.Value);

            if (resultado is DomainError error) {
                _estado.OnNext(EstadoConexion.Desconectado);
                return error;
            }

            _estado.OnNext(EstadoConexion.Conectado);
            return true;
        } catch (Exception ex) {
            _estado.OnNext(EstadoConexion.Desconectado);

            // Mismo traductor: en pantalla, palabras de usuario — jamás el
            // tipo de la excepción
            return new ConnectionError($"No se pudo reconectar: {MensajesError.DescripcionDe(ex)}");
        }
    }

    /// <summary>
    ///     Aviso local en la vista de mensajes (sin pasar por el servidor): los
    ///     cambios de conexión los conoce el cliente, y la UI solo pinta lo que
    ///     hay en los stores — este también entra por ahí, como un mensaje de
    ///     sistema más, para que los dos modos de entrada lo vean igual.
    /// </summary>
    /// <param name="texto">Texto del aviso.</param>
    private void AvisoLocal(string texto) {
        var aviso = new MensajeDto(
            Guid.NewGuid(), MensajesSistema.Autor, texto, DateTime.UtcNow, TipoMensaje.Sistema);

        _mensajes.OnNext([.. _mensajes.Value, aviso]);
    }

    /// <summary>
    ///     Cierra la conexión de forma ordenada (el servidor despide al usuario
    ///     en su canal con OnDisconnectedAsync).
    /// </summary>
    public async Task CerrarAsync() {
        try {
            // Cierre pedido: Closed no avisa. El flag NO se resetea al
            // terminar (SignalR puede entregar Closed tardío); lo hará la
            // próxima ConectarAsync, al empezar la siguiente conexión.
            _cierreIntencionado = true;
            await _conexion.StopAsync();
            _estado.OnNext(EstadoConexion.Desconectado);
        } catch {
            // La conexión ya estaba caída: nada que cerrar, y una salida
            // jamás debe lanzar excepción
        }
    }
}
