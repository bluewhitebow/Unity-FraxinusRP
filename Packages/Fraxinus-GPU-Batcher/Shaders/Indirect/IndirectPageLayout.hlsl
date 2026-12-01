#ifndef FRAXINUS_BATCHER_INDIRECT_PAGE_LAYOUT_INCLUDED
#define FRAXINUS_BATCHER_INDIRECT_PAGE_LAYOUT_INCLUDED

// A page starts with the original 48-byte O2W for each slot, followed by its packed SNORM8 fades.
// Both capacities are multiples of 16 so the fade table fills whole std140 uint4 lanes.
#define FRAXINUS_GATHER_THREADS 128
#if defined(FRAXINUS_INDIRECT_LARGE_PAGE)
    #define FRAXINUS_PAGE_INSTANCES 992
#else
    #define FRAXINUS_PAGE_INSTANCES 240
#endif
#define FRAXINUS_PAGE_VECTORS_PER_INSTANCE 3

#endif
