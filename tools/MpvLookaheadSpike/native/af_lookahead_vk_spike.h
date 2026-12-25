#pragma once

#include "filters/filter.h"

/* Experimental native mpv lookahead node backed by the out-of-process Vulkan MIMO engine. */
struct mp_filter *mp_lookahead_vk_spike_create(struct mp_filter *parent);
