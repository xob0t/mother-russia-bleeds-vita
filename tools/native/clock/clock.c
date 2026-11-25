/* MrbClock: a PS Vita native plugin (PRX) that sets the ARM and GPU clocks, from huntdown-vita's HuntClock
   (same author). The player's start applies the project's power mode (psp2PowerMode); compat/PerfClock.cs
   raises the clocks again through [DllImport("MrbClock")]. The SDK's libScePower_stub has no clock
   functions; build.py makes a stub library for their NIDs. */
#include <kernel.h>
#include <moduleinfo.h>

SCE_MODULE_INFO(MrbClock, SCE_MODULE_ATTR_NONE, 1, 1);

int scePowerSetArmClockFrequency(int mhz);
int scePowerGetArmClockFrequency(void);
int scePowerSetGpuClockFrequency(int mhz);
int scePowerGetGpuClockFrequency(void);
int scePowerGetBusClockFrequency(void);
int scePowerSetGpuXbarClockFrequency(int mhz);
int scePowerGetGpuXbarClockFrequency(void);

#define PRX_EXPORT __declspec(dllexport)

int module_start(SceSize size, const void *arg)
{
	(void)size;
	(void)arg;
	return SCE_KERNEL_START_SUCCESS;
}

int module_stop(SceSize size, const void *arg)
{
	(void)size;
	(void)arg;
	return SCE_KERNEL_STOP_SUCCESS;
}

PRX_EXPORT int MrbClockSetArm(int mhz) { return scePowerSetArmClockFrequency(mhz); }
PRX_EXPORT int MrbClockGetArm(void) { return scePowerGetArmClockFrequency(); }
/* 41, 55, 111, 166 or 222 MHz. */
PRX_EXPORT int MrbClockSetGpu(int mhz) { return scePowerSetGpuClockFrequency(mhz); }
PRX_EXPORT int MrbClockGetGpu(void) { return scePowerGetGpuClockFrequency(); }
PRX_EXPORT int MrbClockGetBus(void) { return scePowerGetBusClockFrequency(); }
/* 111 or 166 MHz. */
PRX_EXPORT int MrbClockSetXbar(int mhz) { return scePowerSetGpuXbarClockFrequency(mhz); }
PRX_EXPORT int MrbClockGetXbar(void) { return scePowerGetGpuXbarClockFrequency(); }
