using AulaChatNet.Server.Models;
using AulaChatNet.Server.Services;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Constantes;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Helpers;
using AulaChatNet.Shared.Results;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AulaChatNet.Server.Hubs;

/// <summary>
///     Hub de SignalR del chat del aula: transporta los mensajes en tiempo real
///     entre los clientes (terminal y Blazor) y el store en memoria.
///     <remarks>
///         Cada canal de la configuración es un GRUPO de SignalR: los mensajes se
///         emiten con <c>Clients.Group(canal)</c>, así cada sala recibe solo lo suyo.
///         Flujo de la Fase 1:
///         <list type="number">
///             <item>
///                 El cliente se conecta al hub y llama a <see cref="ConnectAsync" />
///                 con su nombre (y opcionalmente su canal; si no, el por defecto).
///             </item>
///             <item>
///                 El servidor valida, registra y le envía SOLO a él el historial del
///                 canal (<see cref="ChatHubEventos.HistorialRecibido" />).
///             </item>
///             <item>Cada <see cref="SendAsync" /> se difunde al grupo de su canal.</item>
///             <item>
///                 <see cref="CambiarCanalAsync" /> mueve al usuario entre grupos
///                 (aviso de salida en el viejo, de entrada en el nuevo).
///             </item>
///             <item>Al desconectar se emite "X ha salido del canal" al SUYO.</item>
///         </list>
///         El nombre llega como parámetro de ConnectAsync (y no en OnConnectedAsync)
///         porque SignalR conecta primero y "quién eres" se dice después: así el
///         servidor puede rechazar nombres inválidos o duplicados devolviendo un
///         mensaje de error al cliente.
///         Matiz conocido: en el instante exacto de un cambio de canal puede
///         colarse un mensaje de la sala anterior (carrera inherente a los grupos);
///         el cliente, al recibir el historial del nuevo canal, repinta y lo corrige.
///         La Fase 4.1 pone además una ventana de ráfagas: los mensajes del canal
///         y los privados pasan por <see cref="IControlRafagas" /> antes de difundirse.
///     </remarks>
/// </summary>
/// <example>
///     ws://localhost:5030/hubs/chat
///     <code>
/// await conexion.InvokeAsync(ChatHubMetodos.Conectar, "Ana", "#smr"); // → true si OK
/// await conexion.InvokeAsync(ChatHubMetodos.CambiarCanal, "#daw");    // → true si OK
/// await conexion.InvokeAsync(ChatHubMetodos.Enviar, "Buenas");        // → true si OK
/// </code>
///     Cada retorno es un <c>Result&lt;bool, DomainError&gt;</c>: el caso de éxito
///     es <c>true</c> y el de error, la hoja concreta del dominio (con su mensaje
///     en español), que SignalR serializa con su discriminador <c>tipo</c> para
///     que el cliente sepa QUÉ falló y decida el flujo.
/// </example>
public class ChatHub(IChatStore store, IControlRafagas rafagas, IOptions<ChatConfig> opciones, ILogger<ChatHub> logger)
    : Hub {
    private ChatConfig Config => opciones.Value;

    /// <summary>
    ///     Conexión entrante: aún no hay nombre; el cliente se registrará
    ///     después con <see cref="ConnectAsync" />.
    /// </summary>
    public override async Task OnConnectedAsync() {
        logger.LogInformation(
            "Conexión nueva pendiente de registro: {ConnectionId}", Context.ConnectionId);

        await base.OnConnectedAsync();
    }

    /// <summary>
    ///     Da de alta al usuario en un canal y le envía el historial de ese canal.
    /// </summary>
    /// <param name="usuario">Nombre elegido (se recorta y se valida con ChatConfig).</param>
    /// <param name="canal">Canal a entrar (opcional; si se omite, el por defecto de la config).</param>
    /// <returns>
    ///     <c>true</c> si todo fue correcto; si no, la hoja de error que explica
    ///     el motivo (<see cref="NotFoundError" /> para un canal inexistente,
    ///     <see cref="ValidationError" /> para un nombre inválido y
    ///     <see cref="ConflictError" /> si el nombre ya está en uso). El cliente
    ///     se desconecta en todos los casos menos en el primero.
    /// </returns>
    public async Task<Result<bool, DomainError>> ConnectAsync(string? usuario, string? canal = null) {
        usuario = usuario?.Trim() ?? string.Empty;

        // Si no indican canal, se entra al primero de la configuración
        string? canalCanonico = Config.EncontrarCanal(
            string.IsNullOrWhiteSpace(canal) ? Config.CanalPorDefecto : canal);

        if (canalCanonico is null) {
            string errorCanal = Config.ErrorCanalDesconocido(canal?.Trim() ?? string.Empty);
            logger.LogWarning(
                "Registro rechazado ({ConnectionId}): {Error}", Context.ConnectionId, errorCanal);

            return new NotFoundError(errorCanal);
        }

        // Primero la FORMA del nombre (ChatConfig) y después la UNICIDAD en el
        // canal (store): cada rechazo lleva su TIPO de error, y el tipo es lo
        // que al cliente le dice si debe volver a preguntar el nick o no
        string? errorValidacion = Config.ValidarUsuario(usuario);

        if (errorValidacion is not null) {
            logger.LogWarning(
                "Registro rechazado ({ConnectionId}): {Error}", Context.ConnectionId, errorValidacion);

            return new ValidationError(errorValidacion);
        }

        DomainError? errorRegistro = store.AddUsuario(canalCanonico, usuario, Context.ConnectionId);

        if (errorRegistro is not null) {
            logger.LogWarning(
                "Registro rechazado ({ConnectionId}): {Error}", Context.ConnectionId, errorRegistro);

            return errorRegistro;
        }

        logger.LogInformation(
            "Usuario {Usuario} conectado al canal {Canal} ({ConnectionId})",
            usuario, canalCanonico, Context.ConnectionId);

        // 0) Alta en el GRUPO de SignalR del canal: cada canal es un grupo y
        // sin este paso los envíos a Clients.Group(canal) irían a un grupo
        // vacío y no los recibiría nadie (el historial, que va a Clients.Caller,
        // sí llegaría: por eso el fallo es tan silencioso)
        await Groups.AddToGroupAsync(Context.ConnectionId, canalCanonico);

        // 1) Historial del canal SOLO a este cliente: no se satura a los demás
        await Clients.Caller.SendAsync(ChatHubEventos.HistorialRecibido, store.GetHistorial(canalCanonico));

        // 1b) Reacciones de ese historial SOLO a este cliente: quien llega
        //     tarde también ve los chips de los mensajes que siguen vivos
        await Clients.Caller.SendAsync(ChatHubEventos.ReaccionesRecibidas, store.GetReacciones(canalCanonico));

        // 2) "X se ha unido al canal" a los miembros del canal (también al que entra)
        MensajeDto mensaje = MensajesSistema.UsuarioUnido(usuario);
        store.AddMensaje(canalCanonico, mensaje);
        await Clients.Group(canalCanonico).SendAsync(ChatHubEventos.MensajeNuevo, mensaje);

        // 3) Lista de usuarios del canal actualizada (punto verde de en línea)
        await Clients.Group(canalCanonico).SendAsync(
            ChatHubEventos.ListaUsuariosActualizada, store.GetUsuarios(canalCanonico));

        // 4) Estadísticas globales a TODOS: contadores de total y por sala
        //    para la línea de estado de cada cliente
        await Clients.All.SendAsync(ChatHubEventos.EstadisticasActualizadas, store.GetEstadisticas());

        return true;
    }

    /// <summary>
    ///     Mueve al usuario registrado a otro canal, con los avisos propios de
    ///     salida (en el canal viejo) y entrada (en el nuevo).
    /// </summary>
    /// <param name="canal">Canal de destino (se valida contra la configuración).</param>
    /// <returns>
    ///     <c>true</c> si el cambio fue correcto (o si ya estabas en ese canal);
    ///     si no, <see cref="BusinessRuleError" /> si no estás registrado,
    ///     <see cref="NotFoundError" /> si el canal no existe o el error que
    ///     devuelva el store.
    /// </returns>
    public async Task<Result<bool, DomainError>> CambiarCanalAsync(string? canal) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        string? canalNuevo = Config.EncontrarCanal(canal);

        if (canalNuevo is null) {
            string errorCanal = Config.ErrorCanalDesconocido(canal?.Trim() ?? string.Empty);
            logger.LogWarning(
                "Cambio de canal rechazado ({ConnectionId}): {Error}", Context.ConnectionId, errorCanal);

            return new NotFoundError(errorCanal);
        }

        // Ya está en ese canal: no se emite nada (el cliente solo repinta)
        if (string.Equals(canalNuevo, conexion.Canal, StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        DomainError? error = store.CambiarCanal(Context.ConnectionId, canalNuevo);

        if (error is not null) {
            logger.LogWarning(
                "Cambio de canal rechazado de {Usuario} ({ConnectionId}): {Error}",
                conexion.Usuario, Context.ConnectionId, error);

            return error;
        }

        logger.LogInformation(
            "Usuario {Usuario} cambia de {CanalViejo} a {CanalNuevo}",
            conexion.Usuario, conexion.Canal, canalNuevo);

        // Intercambio de grupos: fuera del canal viejo ANTES de los avisos (el
        // aviso de salida es para los que se quedan, no para el que se marcha)
        // y dentro del nuevo para recibir los mensajes del suyo
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, conexion.Canal);
        await Groups.AddToGroupAsync(Context.ConnectionId, canalNuevo);

        // Aviso de SALIDA en el canal anterior (para los que se quedan allí)
        MensajeDto salida = MensajesSistema.UsuarioSalio(conexion.Usuario);
        store.AddMensaje(conexion.Canal, salida);
        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeNuevo, salida);
        await Clients.Group(conexion.Canal).SendAsync(
            ChatHubEventos.ListaUsuariosActualizada, store.GetUsuarios(conexion.Canal));

        // Historial del nuevo canal SOLO al que cambia (antes del aviso de
        // entrada, para que no se pinte dos veces la unión)
        await Clients.Caller.SendAsync(ChatHubEventos.HistorialRecibido, store.GetHistorial(canalNuevo));

        // Reacciones del nuevo canal SOLO al que cambia: los chips de los
        // mensajes que trae su historial (mismo orden: tras el historial)
        await Clients.Caller.SendAsync(ChatHubEventos.ReaccionesRecibidas, store.GetReacciones(canalNuevo));

        // Aviso de ENTRADA en el nuevo canal
        MensajeDto entrada = MensajesSistema.UsuarioUnido(conexion.Usuario);
        store.AddMensaje(canalNuevo, entrada);
        await Clients.Group(canalNuevo).SendAsync(ChatHubEventos.MensajeNuevo, entrada);
        await Clients.Group(canalNuevo).SendAsync(
            ChatHubEventos.ListaUsuariosActualizada, store.GetUsuarios(canalNuevo));

        // Estadísticas globales a TODOS: los contadores por sala han cambiado
        await Clients.All.SendAsync(ChatHubEventos.EstadisticasActualizadas, store.GetEstadisticas());

        return true;
    }

    /// <summary>
    ///     Cambia el nombre del usuario registrado dentro de su canal actual
    ///     (como "Cambiar apodo" de Discord), con el aviso correspondiente.
    /// </summary>
    /// <param name="nuevoNick">Nuevo nombre (se recorta y se valida con ChatConfig).</param>
    /// <returns>
    ///     <c>true</c> si el cambio fue correcto (o si era el mismo nombre); si
    ///     no, <see cref="BusinessRuleError" /> si no estás registrado,
    ///     <see cref="ValidationError" /> si el nombre no pasa la validación o
    ///     <see cref="ConflictError" /> si ya lo tiene otra persona.
    /// </returns>
    public async Task<Result<bool, DomainError>> CambiarNickAsync(string? nuevoNick) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        nuevoNick = nuevoNick?.Trim() ?? string.Empty;

        string? errorValidacion = Config.ValidarUsuario(nuevoNick);

        if (errorValidacion is not null) {
            logger.LogWarning(
                "Cambio de nick rechazado ({ConnectionId}): {Error}", Context.ConnectionId, errorValidacion);

            return new ValidationError(errorValidacion);
        }

        // Mismo nombre (ignorando mayúsculas): no se emite nada
        if (string.Equals(conexion.Usuario, nuevoNick, StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        DomainError? error = store.CambiarNick(Context.ConnectionId, nuevoNick);

        if (error is not null) {
            logger.LogWarning(
                "Cambio de nick rechazado de {Usuario} ({ConnectionId}): {Error}",
                conexion.Usuario, Context.ConnectionId, error);

            return error;
        }

        logger.LogInformation(
            "Usuario {UsuarioAntiguo} ahora se llama {UsuarioNuevo} ({ConnectionId})",
            conexion.Usuario, nuevoNick, Context.ConnectionId);

        // "X ahora se llama Y" a los miembros del canal (también al propio autor)
        MensajeDto mensaje = MensajesSistema.NickCambiado(conexion.Usuario, nuevoNick);
        store.AddMensaje(conexion.Canal, mensaje);
        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeNuevo, mensaje);

        // Lista actualizada: el nick cambia en el panel de conectados
        await Clients.Group(conexion.Canal).SendAsync(
            ChatHubEventos.ListaUsuariosActualizada, store.GetUsuarios(conexion.Canal));

        return true;
    }

    /// <summary>
    ///     Devuelve los usuarios de CUALQUIER canal (consulta bajo demanda):
    ///     solo responde AL QUE PREGUNTA y no difunde nada a nadie más, por lo
    ///     que sirve para mirar dentro de otra sala sin cambiar de canal.
    /// </summary>
    /// <param name="canal">Canal a consultar (se valida con la configuración).</param>
    /// <returns>La lista de conectados del canal, o null si el canal no existe.</returns>
    public Task<IReadOnlyList<UsuarioConectadoDto>?> ObtenerUsuariosAsync(string? canal) {
        string? canonico = Config.EncontrarCanal(canal);

        if (canonico is null) {
            logger.LogWarning(
                "Consulta de usuarios rechazada ({ConnectionId}): canal {Canal}", Context.ConnectionId, canal);
            return Task.FromResult<IReadOnlyList<UsuarioConectadoDto>?>(null);
        }

        return Task.FromResult<IReadOnlyList<UsuarioConectadoDto>?>(store.GetUsuarios(canonico));
    }

    /// <summary>
    ///     Devuelve una PÁGINA del historial ANTIGUO del canal del que pregunta.
    ///     Es una invocación CON RETORNO (como ObtenerUsuariosAsync) y no un
    ///     evento: aquí no se avisa a nadie, se contesta UNA pregunta.
    /// </summary>
    /// <remarks>
    ///     El canal NO es un parámetro: sale del registro de la conexión, así que
    ///     solo se puede mirar la sala en la que estás y ninguna otra. Si no
    ///     estás registrado, no hay sala propia y devuelve null.
    /// </remarks>
    /// <param name="antesDe">Cursor: marca de tiempo (UTC) del mensaje más antiguo que ya ve el cliente.</param>
    /// <param name="cantidad">Tamaño de página pedido (el servidor lo limita al tope configurado).</param>
    /// <returns>La página, del más antiguo al más reciente; vacío si no queda más historial, null si no estás registrado.</returns>
    public async Task<IReadOnlyList<MensajeDto>?> ObtenerHistorialAsync(DateTime antesDe, int cantidad) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Historial rechazado: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return null;
        }

        logger.LogDebug(
            "Historial de {Canal} pedido por {Usuario}: antes de {AntesDe}, página de {Cantidad}",
            conexion.Canal, conexion.Usuario, antesDe, cantidad);

        return await store.GetAnterioresAsync(conexion.Canal, antesDe, cantidad);
    }

    /// <summary>
    ///     Difunde un mensaje del usuario registrado al grupo de SU canal.
    /// </summary>
    /// <param name="texto">Texto escrito (se valida con ChatConfig).</param>
    /// <returns>
    ///     <c>true</c> si el mensaje salió; si no, <see cref="BusinessRuleError" />
    ///     si no estás registrado o se superó la cuota de ráfagas, o
    ///     <see cref="ValidationError" /> si el texto no es válido.
    /// </returns>
    public async Task<Result<bool, DomainError>> SendAsync(string? texto) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Mensaje rechazado: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        texto = texto?.Trim() ?? string.Empty;

        string? errorValidacion = Config.ValidarMensaje(texto);

        if (errorValidacion is not null) {
            logger.LogWarning(
                "Mensaje rechazado de {Usuario}: {Error}", conexion.Usuario, errorValidacion);

            return new ValidationError(errorValidacion);
        }

        // Control de ráfagas (Fase 4.1): DESPUÉS de validar — un mensaje
        // malformado no consume cuota — y ANTES de tocar store o red. Si la
        // ventana está llena, el intento se cae y el cliente recibe el aviso
        if (!rafagas.Intentar(Context.ConnectionId, DateTime.UtcNow)) {
            logger.LogWarning(
                "Ráfaga: {Usuario} superó el límite de mensajes en {Canal}",
                conexion.Usuario, conexion.Canal);

            return new BusinessRuleError(Config.AvisoRafaga);
        }

        var mensaje = new MensajeDto(
            Guid.NewGuid(), conexion.Usuario, texto, DateTime.UtcNow, TipoMensaje.Normal);

        store.AddMensaje(conexion.Canal, mensaje);

        // Se loguea la longitud, no el contenido: costumbre de buenas prácticas
        // (los logs pueden verse personas no autorizadas)
        logger.LogInformation(
            "{Usuario} envía mensaje de {Longitud} caracteres a {Canal}",
            conexion.Usuario, texto.Length, conexion.Canal);

        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeNuevo, mensaje);

        // Menciones (@ana): el mensaje va igual al canal —la mención NO es
        // un mensaje aparte—; esto es solo un empujoncito dirigido a quien
        // sale nombrado, para que su cliente pite y parpadee
        await NotificarMencionesAsync(conexion, mensaje);

        return true;
    }

    /// <summary>
    ///     Avisa por separado a cada persona nombrada con @ en el mensaje. El
    ///     mensaje ya salió al grupo; este aviso es SOLO un empujoncito
    ///     dirigido por el MISMO camino que los privados —<c>Clients.Client</c>
    ///     con la conexión de quien nombra—: no se abre ningún destino nuevo.
    ///     <remarks>
    ///         Cuatro decisiones:
    ///         <list type="bullet">
    ///             <item>
    ///                 <b>Se emite DESPUÉS del mensaje</b>: SignalR conserva el orden
    ///                 en cada conexión, así que la mención nunca llega antes que el texto
    ///                 que la provoca.
    ///             </item>
    ///             <item>
    ///                 <b>El mensaje no cambia</b>: si a quien nombras no está
    ///                 conectado en el canal, su mensaje sigue siendo un mensaje normal —
    ///                 una mención no es una entrega garantizada, es un aviso.
    ///             </item>
    ///             <item><b>Nunca a uno mismo</b>: mencionarte a ti no es noticia.</item>
    ///             <item>
    ///                 <b>Sin estado y sin persistencia</b>: el aviso viaja y se
    ///                 olvida; el "no visto" lo lleva cada cliente.
    ///             </item>
    ///         </list>
    ///     </remarks>
    /// </summary>
    /// <param name="conexion">Quien escribió el mensaje (emisor y canal).</param>
    /// <param name="mensaje">Mensaje ya emitido al canal.</param>
    private async Task NotificarMencionesAsync(ConexionChat conexion, MensajeDto mensaje) {
        // Guardia barata: sin arroba no hay mención que buscar (y casi
        // ningún mensaje la trae, así que el bucle no se ni mira)
        if (!mensaje.Texto.Contains('@')) {
            return;
        }

        foreach (UsuarioConectadoDto usuario in store.GetUsuarios(conexion.Canal)) {
            // Ni a sí mismo ni a quien no esté nombrado en el texto
            bool esElMismo = string.Equals(
                usuario.Usuario, conexion.Usuario, StringComparison.OrdinalIgnoreCase);

            if (esElMismo || !Menciones.Contiene(mensaje.Texto, usuario.Usuario)) {
                continue;
            }

            // El store resuelve la CONEXIÓN del canal: los nicks son
            // únicos dentro de su sala, no en todo el servidor
            string? destino = store.GetConnectionId(conexion.Canal, usuario.Usuario);

            if (destino is not null) {
                await Clients.Client(destino).SendAsync(
                    ChatHubEventos.MencionRecibida,
                    new MencionDto(conexion.Usuario, conexion.Canal, mensaje.Texto, mensaje.Timestamp));
            }
        }
    }

    /// <summary>
    ///     Avisa de que este usuario está escribiendo en SU canal. El QUINTO
    ///     destino de SignalR del proyecto: <c>Clients.OthersInGroup</c>, todos
    ///     los miembros de la sala MENOS el que escribe (para él no es noticia
    ///     saber que se está escribiendo a sí mismo).
    ///     <remarks>
    ///         Tres decisiones que hacen de esto un aviso inocuo:
    ///         <list type="bullet">
    ///             <item>
    ///                 <b>Sin estado en el servidor</b>: no se guarda quién escribe ni
    ///                 cuándo. Cada cliente caduca sus propias marcas a los cinco segundos,
    ///                 así que nadie tiene nada que limpiar al desconectar.
    ///             </item>
    ///             <item>
    ///                 <b>Sin <c>AddMensaje</c></b>: la señal no entra en el historial
    ///                 ni en la cola de escritura de SQLite — una pulsación de teclas no es
    ///                 un mensaje.
    ///             </item>
    ///             <item>
    ///                 <b>Sin texto</b>: solo viaja el nombre de quien escribe, nunca
    ///                 lo que está escribiendo.
    ///             </item>
    ///         </list>
    ///     </remarks>
    /// </summary>
    /// <returns>
    ///     <c>true</c> si la señal se emitió; <see cref="BusinessRuleError" />
    ///     si la conexión no estaba registrada.
    /// </returns>
    public async Task<Result<bool, DomainError>> EscribiendoAsync() {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Señal de escritura rechazada: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        // Log a nivel Debug a propósito: una señal por segundo y persona no
        // debe llenar el fichero de log (el nivel por defecto es Information)
        logger.LogDebug(
            "Señal de escritura de {Usuario} en {Canal}", conexion.Usuario, conexion.Canal);

        await Clients.OthersInGroup(conexion.Canal).SendAsync(
            ChatHubEventos.Escribiendo, conexion.Usuario);

        return true;
    }

    /// <summary>
    ///     Alterna una reacción sobre un mensaje del canal del usuario: si ya la
    ///     tenía, se la quita; si no, se la pone. Difunde el estado COMPLETO del
    ///     mensaje a <c>Clients.Group</c> — el emisor incluido, porque él también
    ///     debe ver su propio chip (a diferencia de la señal de escritura, aquí
    ///     la noticia es para todos).
    ///     <remarks>
    ///         Cuatro reglas que sostienen este método y que conviene leer juntas:
    ///         <list type="number">
    ///             <item>
    ///                 El emoji se valida contra la lista CERRADA de
    ///                 <see cref="EmojisReaccion" />: de la red llega lo que quiera, y sin
    ///                 esa puerta cualquier texto libre ensuciaría el canal para todos.
    ///             </item>
    ///             <item>
    ///                 Solo se reacciona a mensajes NORMALES que sigan en la caché del
    ///                 canal del emisor: los avisos de sistema no lo son, y lo que salió de
    ///                 la caché circular ya no se puede reaccionar.
    ///             </item>
    ///             <item>
    ///                 <b>No se llama a <c>AddMensaje</c> ni se persiste nada</b>: una
    ///                 reacción no es un mensaje y no debe entrar en el historial de SQLite.
    ///                 Sin autenticación, el nombre que dejaste libre al reiniciar lo puede
    ///                 coger cualquiera y se llevaría tus reacciones: efímero, como los
    ///                 privados.
    ///             </item>
    ///             <item>
    ///                 El servidor es la ÚNICA fuente de verdad: el cliente solo
    ///                 invoca, y el estado que pinta viene del evento, nunca de un cálculo
    ///                 propio — así no hay dos pantallas que puedan discrepar.
    ///             </item>
    ///         </list>
    ///     </remarks>
    /// </summary>
    /// <param name="idMensaje">Identificador del mensaje a reaccionar.</param>
    /// <param name="emoji">Emoji escrito por el cliente (se canoniciza y se valida aquí).</param>
    /// <returns>
    ///     <c>true</c> si el alterna fue correcto; si no,
    ///     <see cref="BusinessRuleError" /> si no estás registrado,
    ///     <see cref="ValidationError" /> si el emoji no está en la lista admitida
    ///     o <see cref="NotFoundError" /> si el mensaje ya no está en el canal.
    /// </returns>
    public async Task<Result<bool, DomainError>> ReaccionarAsync(Guid idMensaje, string? emoji) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Reacción rechazada: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        string? canonico = EmojisReaccion.Canonico(emoji);

        if (canonico is null) {
            logger.LogWarning(
                "Reacción rechazada de {Usuario}: emoji no admitido", conexion.Usuario);

            return new ValidationError($"Emoji no admitido. Usa: {EmojisReaccion.ListaLegible}");
        }

        ReaccionesMensajeDto? estado = store.AlternarReaccion(conexion.Canal, idMensaje, canonico, conexion.Usuario);

        if (estado is null) {
            logger.LogWarning(
                "Reacción rechazada de {Usuario}: el mensaje {IdMensaje} no está en {Canal}",
                conexion.Usuario, idMensaje, conexion.Canal);

            return new NotFoundError("Ese mensaje ya no está en el canal");
        }

        logger.LogInformation(
            "{Usuario} reacciona {Emoji} al mensaje {IdMensaje} en {Canal}",
            conexion.Usuario, canonico, idMensaje, conexion.Canal);

        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.ReaccionActualizada, estado);

        return true;
    }

    /// <summary>
    ///     Edita el texto de UN mensaje del canal: lo sustituye en la caché y en
    ///     SQLite, y difunde el resultado COMPLETO a todo el grupo — cada cliente
    ///     busca por Id y sustituye su fila en el sitio donde estaba, el mismo
    ///     mecanismo de reemplazo que ya usan las reacciones.
    /// </summary>
    /// <remarks>
    ///     Cinco reglas que sostienen este método y que conviene leer juntas:
    ///     <list type="number">
    ///         <item>
    ///             El canal sale del REGISTRO de la conexión (como en la paginación
    ///             de la Fase 4.3): solo se puede editar en la sala en la que estás.
    ///         </item>
    ///         <item>
    ///             El nuevo texto pasa por la MISMA validación que un envío normal:
    ///             una edición no es una puerta trasera para saltarse los límites.
    ///         </item>
    ///         <item>
    ///             Solo mensajes NORMALES y PROPIOS: los avisos de sistema no los
    ///             edita nadie (el store lo comprueba con el nick normalizado), y lo
    ///             rechazado vuelve al cliente como error en español.
    ///         </item>
    ///         <item>
    ///             El <c>Timestamp</c> NO cambia: es el cursor con el que se pagina
    ///             el historial (Fase 4.3) y el orden de la vista; moverlo descolocaría a
    ///             todos los clientes.
    ///         </item>
    ///         <item>
    ///             Sin ráfaga ni reaviso de mención: no es un mensaje NUEVO. El
    ///             texto del canal cambia, pero nadie vuelve a pitar por una mención que
    ///             ya se notificó en su día.
    ///         </item>
    ///     </list>
    /// </remarks>
    /// <param name="idMensaje">Identificador del mensaje a editar.</param>
    /// <param name="texto">Nuevo texto (se valida con ChatConfig).</param>
    /// <returns>
    ///     <c>true</c> si la edición salió; si no, la hoja que explica el motivo
    ///     —<see cref="BusinessRuleError" /> para no registrado, mensaje ajeno o
    ///     mensaje de sistema, <see cref="ValidationError" /> para un texto
    ///     inválido y <see cref="NotFoundError" /> si ya no está en el canal—.
    /// </returns>
    public async Task<Result<bool, DomainError>> EditarMensajeAsync(Guid idMensaje, string? texto) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Edición rechazada: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        texto = texto?.Trim() ?? string.Empty;

        string? errorValidacion = Config.ValidarMensaje(texto);

        if (errorValidacion is not null) {
            logger.LogWarning(
                "Edición rechazada de {Usuario}: {Error}", conexion.Usuario, errorValidacion);

            return new ValidationError(errorValidacion);
        }

        (MensajeDto? mensaje, DomainError? errorEdicion) = await store.EditarMensajeAsync(
            conexion.Canal, idMensaje, texto, conexion.Usuario);

        // El store nunca devuelve (null, null): o hay mensaje, o hay error.
        // Esta guarda deja además a las dos variables estrechadas para
        // compilar sin advertencias de nulabilidad. Ojo: un Result no admite
        // "null" que devolver, así que la rama imposible se cierra con un
        // error de dominio en lugar de dejar el retorno sin asignar
        if (errorEdicion is not null || mensaje is null) {
            logger.LogWarning(
                "Edición rechazada de {Usuario}: {Error} (mensaje {IdMensaje} en {Canal})",
                conexion.Usuario, errorEdicion, idMensaje, conexion.Canal);

            return errorEdicion ?? new BusinessRuleError("No se pudo editar el mensaje");
        }

        // Se loguea la longitud, no el contenido (mismo criterio que SendAsync:
        // los logs pueden verse personas no autorizadas)
        logger.LogInformation(
            "{Usuario} edita un mensaje de {Longitud} caracteres en {Canal}",
            conexion.Usuario, texto.Length, conexion.Canal);

        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeEditado, mensaje);

        return true;
    }

    /// <summary>
    ///     Borra UN mensaje del canal de la caché y de SQLite, y avisa a todo el
    ///     grupo con su Id: cada cliente quita la fila si la tiene. El borrado es
    ///     definitivo — no queda copia en disco ni en ninguna página de historial.
    /// </summary>
    /// <remarks>
    ///     Mismas reglas que <see cref="EditarMensajeAsync" /> (canal del registro,
    ///     propiedad normalizada, solo mensajes normales, sin ráfaga), y una más:
    ///     el servidor también libera las reacciones del mensaje borrado, que sin
    ///     fila que mostrar serían basura con dueño perdido. Los clientes, por su
    ///     parte, quitan además SU copia de esas reacciones al recibir el evento.
    /// </remarks>
    /// <param name="idMensaje">Identificador del mensaje a borrar.</param>
    /// <returns>
    ///     <c>true</c> si se borró; si no, <see cref="BusinessRuleError" /> para
    ///     no registrado, mensaje ajeno o mensaje de sistema, y
    ///     <see cref="NotFoundError" /> si ya no estaba en el canal.
    /// </returns>
    public async Task<Result<bool, DomainError>> BorrarMensajeAsync(Guid idMensaje) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Borrado rechazado: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        (bool borrado, DomainError? errorBorrado) = await store.BorrarMensajeAsync(
            conexion.Canal, idMensaje, conexion.Usuario);

        // Por contrato, sin borrado hay error (mismo cierre que en la edición:
        // un Result no admite "null" que devolver)
        if (!borrado) {
            logger.LogWarning(
                "Borrado rechazado de {Usuario}: {Error} (mensaje {IdMensaje} en {Canal})",
                conexion.Usuario, errorBorrado, idMensaje, conexion.Canal);

            return errorBorrado ?? new BusinessRuleError("No se pudo borrar el mensaje");
        }

        logger.LogInformation(
            "{Usuario} borra un mensaje en {Canal} ({IdMensaje})",
            conexion.Usuario, conexion.Canal, idMensaje);

        await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeBorrado, idMensaje);

        return true;
    }

    /// <summary>
    ///     Envía un mensaje a UNA persona concreta del canal del emisor, sin que
    ///     lo vea nadie más. Es el CUARTO destino de SignalR del proyecto:
    ///     <c>Group</c> (todo el canal), <c>Caller</c> (solo el que pregunta) y
    ///     <c>All</c> (todos) ya estaban; este va a dos conexiones concretas.
    ///     <remarks>
    ///         Cuatro reglas que sostienen la privacidad de este método, y que
    ///         conviene leer juntas porque son las que lo hacen seguro:
    ///         <list type="number">
    ///             <item>
    ///                 El destinatario se busca <b>dentro del canal del emisor</b>: los
    ///                 nombres solo son únicos en una sala, así que sin ese filtro dos
    ///                 personas distintas podrían llamarse igual en salas distintas.
    ///             </item>
    ///             <item>
    ///                 <b>No se llama a <c>AddMensaje</c></b>: el privado no entra en el
    ///                 historial de canal ni en su cola de escritura, de modo que quien entre
    ///                 después no se lo puede encontrar.
    ///             </item>
    ///             <item>
    ///                 <b>No se persiste</b>: sin autenticación, el nombre que dejaste
    ///                 libre al reiniciar lo puede coger cualquiera y se llevaría tus
    ///                 mensajes privados. Efímero es la única opción honesta.
    ///             </item>
    ///             <item>
    ///                 El eco al autor sale del MISMO servidor: las dos partes reciben
    ///                 el mismo objeto en el mismo orden, sin montar la vista a mano.
    ///             </item>
    ///         </list>
    ///     </remarks>
    /// </summary>
    /// <param name="destinatario">Nombre de quien lo recibe (en el canal del emisor).</param>
    /// <param name="texto">Texto escrito (misma validación que un mensaje normal).</param>
    /// <returns>
    ///     <c>true</c> si el privado salió; si no, <see cref="ValidationError" />
    ///     para destinatario o texto vacíos, <see cref="BusinessRuleError" /> si
    ///     no estás registrado, te lo envías a ti mismo o hay ráfaga, y
    ///     <see cref="NotFoundError" /> si en tu canal no hay nadie con ese nombre.
    /// </returns>
    public async Task<Result<bool, DomainError>> EnviarPrivadoAsync(string? destinatario, string? texto) {
        ConexionChat? conexion = store.GetConexion(Context.ConnectionId);

        if (conexion is null) {
            logger.LogWarning(
                "Privado rechazado: la conexión {ConnectionId} no está registrada",
                Context.ConnectionId);

            return new BusinessRuleError("No estás registrado en el canal, vuelve a conectarte");
        }

        destinatario = destinatario?.Trim() ?? string.Empty;

        if (destinatario.Length == 0) {
            return new ValidationError(Config.ErrorPrivadoDestinoVacio);
        }

        // Mismo nombre solo en mayúsculas: es la misma persona (el store
        // compara igual cuando da de alta, así que las dos reglas cuadran)
        if (string.Equals(conexion.Usuario, destinatario, StringComparison.OrdinalIgnoreCase)) {
            return new BusinessRuleError(Config.ErrorPrivadoAUnoMismo);
        }

        texto = texto?.Trim() ?? string.Empty;

        string? errorValidacion = Config.ValidarMensaje(texto);

        if (errorValidacion is not null) {
            logger.LogWarning(
                "Privado rechazado de {Usuario}: {Error}", conexion.Usuario, errorValidacion);

            return new ValidationError(errorValidacion);
        }

        // Mismo control de ráfagas que en SendAsync: los privados son
        // escritura del aula y comparten la CUOTA de la conexión
        if (!rafagas.Intentar(Context.ConnectionId, DateTime.UtcNow)) {
            logger.LogWarning(
                "Ráfaga: {Usuario} superó el límite de privados hacia {Destinatario}",
                conexion.Usuario, destinatario);

            return new BusinessRuleError(Config.AvisoRafaga);
        }

        // El canal del emisor decide a quién se puede hablar: nadie de otra
        // sala (y null significa "no hay nadie con ese nombre AQUÍ")
        string? connectionIdDestino = store.GetConnectionId(conexion.Canal, destinatario);

        if (connectionIdDestino is null) {
            logger.LogWarning(
                "Privado rechazado de {Usuario} a {Destinatario}: sin destino en {Canal}",
                conexion.Usuario, destinatario, conexion.Canal);

            return new NotFoundError(Config.ErrorPrivadoSinDestino(destinatario));
        }

        var mensaje = new MensajePrivadoDto(
            Guid.NewGuid(), conexion.Usuario, destinatario, texto, DateTime.UtcNow);

        // Se loguea la longitud, no el contenido (mismo criterio que SendAsync:
        // los logs pueden verse personas no autorizadas)
        logger.LogInformation(
            "{Usuario} envía un privado de {Longitud} caracteres a {Destinatario} ({Canal})",
            conexion.Usuario, texto.Length, destinatario, conexion.Canal);

        // Primero al destinatario y después el eco al autor (Clients.Caller):
        // un único emisor, dos destinos concretos, jamás Clients.Group
        await Clients.Client(connectionIdDestino).SendAsync(ChatHubEventos.PrivadoRecibido, mensaje);
        await Clients.Caller.SendAsync(ChatHubEventos.PrivadoRecibido, mensaje);

        return true;
    }

    /// <summary>
    ///     Desconexión: si el usuario ya estaba registrado, se despide en su
    ///     nombre dentro de SU canal y se actualiza su lista de conectados.
    /// </summary>
    /// <param name="exception">Excepción que causó la caída, si la hubo.</param>
    public override async Task OnDisconnectedAsync(Exception? exception) {
        // La cuota de ráfagas era de ESTA conexión: al morir, se olvida
        rafagas.Limpiar(Context.ConnectionId);

        // SignalR da de baja esta conexión de todos sus grupos al cerrarse,
        // así que no hace falta quitarla del canal a mano
        ConexionChat? conexion = store.RemoveUsuario(Context.ConnectionId);

        if (conexion is not null) {
            if (exception is not null) {
                logger.LogWarning(exception,
                    "Usuario {Usuario} se desconectó con error ({ConnectionId})",
                    conexion.Usuario, Context.ConnectionId);
            } else {
                logger.LogInformation(
                    "Usuario {Usuario} desconectado de {Canal} ({ConnectionId})",
                    conexion.Usuario, conexion.Canal, Context.ConnectionId);
            }

            MensajeDto mensaje = MensajesSistema.UsuarioSalio(conexion.Usuario);
            store.AddMensaje(conexion.Canal, mensaje);

            // El aviso es solo para los miembros de ese canal
            await Clients.Group(conexion.Canal).SendAsync(ChatHubEventos.MensajeNuevo, mensaje);
            await Clients.Group(conexion.Canal).SendAsync(
                ChatHubEventos.ListaUsuariosActualizada, store.GetUsuarios(conexion.Canal));

            // Estadísticas globales a TODOS: uno menos conectado
            await Clients.All.SendAsync(ChatHubEventos.EstadisticasActualizadas, store.GetEstadisticas());
        } else {
            logger.LogInformation(
                "Conexión sin registrar cerrada: {ConnectionId}", Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }
}
