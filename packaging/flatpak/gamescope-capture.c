/* A source for the video stream gamescope publishes on PipeWire (the node named "gamescope"):
 * the composited picture of a gamescope session, such as SteamOS's Game Mode. It needs no
 * portal, there is none in such a session. Built into obs's linux-pipewire module by the
 * flatpak manifest, for the helpers in pipewire.c. */

#include "pipewire.h"

#include <fcntl.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

#define GAMESCOPE_NODE_NAME "gamescope"

struct gamescope_capture {
	obs_source_t *source;
	obs_pipewire *obs_pw;
	obs_pipewire_stream *obs_pw_stream;
	uint32_t node_id;
	bool found;
};

/* the socket of the session's PipeWire daemon, which the helpers want as a connected fd */
static int connect_pipewire_socket(void)
{
	const char *runtime_dir = getenv("PIPEWIRE_RUNTIME_DIR");
	const char *remote = getenv("PIPEWIRE_REMOTE");
	struct sockaddr_un addr = {.sun_family = AF_UNIX};

	if (!runtime_dir)
		runtime_dir = getenv("XDG_RUNTIME_DIR");
	if (!remote)
		remote = "pipewire-0";
	if (!runtime_dir)
		return -1;

	if (remote[0] == '/')
		snprintf(addr.sun_path, sizeof(addr.sun_path), "%s", remote);
	else
		snprintf(addr.sun_path, sizeof(addr.sun_path), "%s/%s", runtime_dir, remote);

	int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
	if (fd < 0)
		return -1;
	if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
		blog(LOG_WARNING, "[gamescope-capture] Could not connect to %s: %m", addr.sun_path);
		close(fd);
		return -1;
	}
	return fd;
}

static void on_registry_global_cb(void *user_data, uint32_t id, uint32_t permissions, const char *type,
				  uint32_t version, const struct spa_dict *props)
{
	UNUSED_PARAMETER(permissions);
	UNUSED_PARAMETER(version);

	struct gamescope_capture *capture = user_data;

	if (capture->found || !props || strcmp(type, PW_TYPE_INTERFACE_Node) != 0)
		return;

	const char *name = spa_dict_lookup(props, PW_KEY_NODE_NAME);
	const char *media_class = spa_dict_lookup(props, PW_KEY_MEDIA_CLASS);
	if (!name || strcmp(name, GAMESCOPE_NODE_NAME) != 0)
		return;
	if (!media_class || strcmp(media_class, "Video/Source") != 0)
		return;

	capture->node_id = id;
	capture->found = true;
}

static const struct pw_registry_events registry_events = {
	PW_VERSION_REGISTRY_EVENTS,
	.global = on_registry_global_cb,
};

static const char *gamescope_capture_get_name(void *data)
{
	UNUSED_PARAMETER(data);
	return "Gamescope Capture (PipeWire)";
}

static void gamescope_capture_destroy(void *data)
{
	struct gamescope_capture *capture = data;

	if (!capture)
		return;
	if (capture->obs_pw_stream)
		obs_pipewire_stream_destroy(capture->obs_pw_stream);
	if (capture->obs_pw)
		obs_pipewire_destroy(capture->obs_pw);
	bfree(capture);
}

static void *gamescope_capture_create(obs_data_t *settings, obs_source_t *source)
{
	UNUSED_PARAMETER(settings);

	struct gamescope_capture *capture = bzalloc(sizeof(struct gamescope_capture));
	capture->source = source;

	int fd = connect_pipewire_socket();
	if (fd < 0)
		return capture;

	capture->obs_pw = obs_pipewire_connect_fd(fd, &registry_events, capture);
	close(fd);
	if (!capture->obs_pw)
		return capture;

	/* the nodes that exist already are announced by the time this returns */
	obs_pipewire_roundtrip(capture->obs_pw);
	if (!capture->found) {
		blog(LOG_WARNING, "[gamescope-capture] No gamescope stream on PipeWire");
		return capture;
	}

	struct obs_pipewire_connect_stream_info connect_info = {
		.stream_name = "RePlays (gamescope)",
		.stream_properties = pw_properties_new(PW_KEY_MEDIA_TYPE, "Video", PW_KEY_MEDIA_CATEGORY, "Capture",
						       PW_KEY_MEDIA_ROLE, "Screen", NULL),
		.screencast = {.cursor_visible = true},
	};
	capture->obs_pw_stream =
		obs_pipewire_connect_stream(capture->obs_pw, capture->source, capture->node_id, &connect_info);
	blog(LOG_INFO, "[gamescope-capture] Connected to gamescope node %u", capture->node_id);

	return capture;
}

static void gamescope_capture_show(void *data)
{
	struct gamescope_capture *capture = data;

	if (capture->obs_pw_stream)
		obs_pipewire_stream_show(capture->obs_pw_stream);
}

static void gamescope_capture_hide(void *data)
{
	struct gamescope_capture *capture = data;

	if (capture->obs_pw_stream)
		obs_pipewire_stream_hide(capture->obs_pw_stream);
}

static uint32_t gamescope_capture_get_width(void *data)
{
	struct gamescope_capture *capture = data;

	return capture->obs_pw_stream ? obs_pipewire_stream_get_width(capture->obs_pw_stream) : 0;
}

static uint32_t gamescope_capture_get_height(void *data)
{
	struct gamescope_capture *capture = data;

	return capture->obs_pw_stream ? obs_pipewire_stream_get_height(capture->obs_pw_stream) : 0;
}

static void gamescope_capture_video_render(void *data, gs_effect_t *effect)
{
	struct gamescope_capture *capture = data;

	if (capture->obs_pw_stream)
		obs_pipewire_stream_video_render(capture->obs_pw_stream, effect);
}

void gamescope_capture_load(void)
{
	const struct obs_source_info gamescope_capture_info = {
		.id = "gamescope-capture-source",
		.type = OBS_SOURCE_TYPE_INPUT,
		.output_flags = OBS_SOURCE_VIDEO,
		.get_name = gamescope_capture_get_name,
		.create = gamescope_capture_create,
		.destroy = gamescope_capture_destroy,
		.show = gamescope_capture_show,
		.hide = gamescope_capture_hide,
		.get_width = gamescope_capture_get_width,
		.get_height = gamescope_capture_get_height,
		.video_render = gamescope_capture_video_render,
		.icon_type = OBS_ICON_TYPE_GAME_CAPTURE,
	};
	obs_register_source(&gamescope_capture_info);
}
