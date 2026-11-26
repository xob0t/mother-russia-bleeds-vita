/* MrbClock's thread profiler (compat/PerfThreads.cs, docs/perf.md "Thread profiler").
   A sampler thread asks the kernel every period which thread runs on each CPU (sceKernelGetThreadRunStatus):
   that finds this process's threads (Unity's main thread, the render worker, FMOD's mixer, the loader, ...) and
   counts, per CPU, the samples in this process, in other processes (the system) and idle. The C# side then reads
   each found thread's exact run time, priority, CPU and preemption counts (sceKernelGetThreadInfo) and the CPUs'
   idle clocks (sceKernelGetSystemInfo). The sampler's own CPU always shows the sampler, so it floats over the
   three user CPUs and its own samples are counted apart. */
#include <kernel.h>

#define PRX_EXPORT __declspec(dllexport)
#define MAX_THREADS 128

static volatile SceUID s_threads[MAX_THREADS];
static volatile int s_threadCount;
/* per CPU: own process, other process, idle, the sampler itself */
static volatile unsigned int s_samples[SCE_KERNEL_MAX_CPU][4];
static volatile int s_period = 1000;
static volatile int s_lastError;
static SceUID s_sampler = -1;
static SceUID s_process;

static void remember(SceUID thread)
{
	int i, n = s_threadCount;
	for (i = 0; i < n; i++)
		if (s_threads[i] == thread) return;
	if (n < MAX_THREADS)
	{
		s_threads[n] = thread;
		s_threadCount = n + 1;
	}
}

static void sample(SceUID self)
{
	SceKernelThreadRunStatus status;
	int cpu, r;
	status.size = sizeof(status);
	r = sceKernelGetThreadRunStatus(&status);
	if (r < 0)
	{
		s_lastError = r;
		return;
	}
	for (cpu = 0; cpu < SCE_KERNEL_MAX_CPU; cpu++)
	{
		SceUID thread = status.cpuInfo[cpu].threadId;
		if (thread == self)
			s_samples[cpu][3]++;
		else if (thread <= 0)
			s_samples[cpu][2]++;
		else if (status.cpuInfo[cpu].processId == s_process)
		{
			s_samples[cpu][0]++;
			remember(thread);
		}
		else
			s_samples[cpu][1]++;
	}
}

static SceInt32 sampler(SceSize size, void *arg)
{
	SceUID self = sceKernelGetThreadId();
	(void)size;
	(void)arg;
	for (;;)
	{
		sample(self);
		sceKernelDelayThread(s_period);
	}
	return 0;
}

/* One sample from the calling thread (the main thread, each frame): no thread of our own. Creating the sampler
   thread made the player's texture upload run out of heap at the menu in 2 of 3 runs (docs/perf.md), so this is
   the default; the caller's own CPU counts as the caller ("sampler" column). */
PRX_EXPORT int MrbProfPoll(void)
{
	SceUID self = sceKernelGetThreadId();
	if (s_process == 0)
	{
		s_process = sceKernelGetProcessId();
		remember(self);
	}
	sample(self);
	return 0;
}

/* Start the sampler (once); later calls only change the period. Returns 0 or the kernel's error. */
PRX_EXPORT int MrbProfStart(int periodUs)
{
	int r;
	if (periodUs >= 100) s_period = periodUs;
	if (s_sampler >= 0) return 0;
	s_process = sceKernelGetProcessId();
	remember(sceKernelGetThreadId());
	s_sampler = sceKernelCreateThread("MrbProfSampler", sampler, SCE_KERNEL_HIGHEST_PRIORITY_USER, 0x1000, 0,
	                                  SCE_KERNEL_CPU_MASK_USER_ALL, SCE_NULL);
	if (s_sampler < 0) return s_sampler;
	r = sceKernelStartThread(s_sampler, 0, SCE_NULL);
	if (r < 0) return r;
	return 0;
}

/* The sampler's thread id, or a negative error. */
PRX_EXPORT int MrbProfSamplerId(void) { return s_sampler; }

/* The last error of sceKernelGetThreadRunStatus (0: none). */
PRX_EXPORT int MrbProfLastError(void) { return s_lastError; }

/* This process's threads seen so far (and the caller's): up to capacity ids into uids; returns how many. */
PRX_EXPORT int MrbProfThreads(int *uids, int capacity)
{
	int i, n = s_threadCount;
	if (n > capacity) n = capacity;
	for (i = 0; i < n; i++) uids[i] = s_threads[i];
	return n;
}

/* The per-CPU sample counts since the last call (4 CPUs x own, other process, idle, sampler), then zeroed. */
PRX_EXPORT int MrbProfSamples(int *out)
{
	int cpu, k;
	for (cpu = 0; cpu < SCE_KERNEL_MAX_CPU; cpu++)
		for (k = 0; k < 4; k++)
		{
			out[cpu * 4 + k] = (int)s_samples[cpu][k];
			s_samples[cpu][k] = 0;
		}
	return SCE_KERNEL_MAX_CPU;
}

/* The calling thread's id (the audio mixer's, from OnAudioFilterRead). */
PRX_EXPORT int MrbThreadSelf(void) { return sceKernelGetThreadId(); }

/* A thread's state: out[0..11] = run time us (low, high), current priority, affinity mask, current CPU, last
   CPU, preemptions by interrupts, preemptions by threads, releases, CPU changes, status, wait type; name gets up to
   32 bytes. Returns 0 or the kernel's error. */
PRX_EXPORT int MrbThreadInfo(int uid, int *out, char *name)
{
	SceKernelThreadInfo info;
	int i, r;
	info.size = sizeof(info);
	r = sceKernelGetThreadInfo(uid, &info);
	if (r < 0) return r;
	out[0] = (int)info.runClocks.u.low;
	out[1] = (int)info.runClocks.u.hi;
	out[2] = info.currentPriority;
	out[3] = info.currentCpuAffinityMask;
	out[4] = info.currentCpuId;
	out[5] = info.lastExecutedCpuId;
	out[6] = (int)info.intrPreemptCount;
	out[7] = (int)info.threadPreemptCount;
	out[8] = (int)info.threadReleaseCount;
	out[9] = info.changeCpuCount;
	out[10] = (int)info.status;
	out[11] = (int)info.waitType;
	for (i = 0; i < 31 && info.name[i]; i++) name[i] = info.name[i];
	name[i] = 0;
	return 0;
}

/* The CPUs' idle time and counters: out[cpu * 4 + 0..3] = idle us (low, high), wake-ups from idle, context switches. */
PRX_EXPORT int MrbSystemInfo(int *out)
{
	SceKernelSystemInfo info;
	int cpu, r;
	info.size = sizeof(info);
	r = sceKernelGetSystemInfo(&info);
	if (r < 0) return r;
	for (cpu = 0; cpu < SCE_KERNEL_MAX_CPU; cpu++)
	{
		out[cpu * 4 + 0] = (int)info.cpuInfo[cpu].idleClock.u.low;
		out[cpu * 4 + 1] = (int)info.cpuInfo[cpu].idleClock.u.hi;
		out[cpu * 4 + 2] = (int)info.cpuInfo[cpu].comesOutOfIdleCount;
		out[cpu * 4 + 3] = (int)info.cpuInfo[cpu].threadSwitchCount;
	}
	return (int)info.activeCpuMask;
}

/* The process's clock in us (low 32 bits; the C# side handles the wrap). */
PRX_EXPORT int MrbNowUs(void) { return (int)sceKernelGetProcessTimeLow(); }
