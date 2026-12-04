/*  pipe.c

This file is part of a program that implements a Software-Defined Radio.

Copyright (C) 2014 Warren Pratt, NR0V

This program is free software; you can redistribute it and/or
modify it under the terms of the GNU General Public License
as published by the Free Software Foundation; either version 2
of the License, or (at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program; if not, write to the Free Software
Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

The author can be reached by email at

warren@wpratt.com

----------------------------------------------------------------------------------------------
Modified by Christos Nikolaou (SV1EIA) 2026 -- thetis-rade fork.
Adds RADE V1 digital-voice splice points in the TX/RX hot path.
Christos Nikolaou can be reached by email at : sv1eia@gmail.com
----------------------------------------------------------------------------------------------
*/

#include "cmcomm.h"

pipe pip  = {0};
PIPE ppip = &pip;

/********************************************************************************************************
*   Brick-SDR: extra slices (receivers 3 and 4 = streams 2 and 3).                                      *
*   Their audio is not sent to the main mixer or to a VAC of their own: each block is queued here and   *
*   added to the audio of RX1 (stream 0) in xpipe(), so it is heard wherever RX1 is heard (VAC 1, the   *
*   main output, TCI, recorder) without any change of the mixers.                                       *
********************************************************************************************************/
#define SLICE_COUNT		(2)
#define SLICE_RING		(8)
static double*          slice_ring[SLICE_COUNT][SLICE_RING];
static int              slice_head[SLICE_COUNT], slice_count[SLICE_COUNT];
static volatile LONG    slice_on[SLICE_COUNT];
static volatile LONG    slice_mute = 0;                                  /* MUTE of RX1 / mute all: the slices are silent too */
static volatile LONG    slice_tx = 0;                                    /* transmitting: the slices are silent */
static volatile LONG    slice_hold_until = 0;                            /* GetTickCount() until which they stay silent after the transmission */
static double           slice_gain = 1.0;                                /* current level of the slices (ramped) */
static double*          slice_tmp = 0;
static CRITICAL_SECTION slice_cs;
static volatile LONG    slice_init = 0;

static void slice_setup()
{
	int s, i;
	if (_InterlockedCompareExchange(&slice_init, 1, 0) != 0) return;
	InitializeCriticalSectionAndSpinCount(&slice_cs, 2500);
	slice_tmp = (double *) malloc0 (getbuffsize (pcm->cmMAXAudioRate) * sizeof (complex));
	for (s = 0; s < SLICE_COUNT; s++)
		for (i = 0; i < SLICE_RING; i++)
			slice_ring[s][i] = (double *) malloc0 (getbuffsize (pcm->cmMAXAudioRate) * sizeof (complex));
}

PORT void SetSliceTx(int tx)
{
	if (!tx) _InterlockedExchange(&slice_hold_until, (LONG)(GetTickCount() + 350));
	_InterlockedExchange(&slice_tx, tx != 0);
}

PORT void SetSliceMute(int mute)
{
	_InterlockedExchange(&slice_mute, mute != 0);
}

PORT void SetSliceMix(int slice, int on)
{
	if (slice < 0 || slice >= SLICE_COUNT) return;
	slice_setup();
	EnterCriticalSection(&slice_cs);
	slice_head[slice] = 0;
	slice_count[slice] = 0;
	_InterlockedExchange(&slice_on[slice], on != 0);
	LeaveCriticalSection(&slice_cs);
}

// slice audio produced (streams 2 and 3)
static void slice_push(int slice, double* buff, int nsamples)
{
	int pos;
	if (slice < 0 || slice >= SLICE_COUNT || !_InterlockedAnd(&slice_on[slice], 1) || !slice_init) return;
	EnterCriticalSection(&slice_cs);
	if (slice_count[slice] == SLICE_RING)								// too much waiting: drop the oldest block
	{
		slice_head[slice] = (slice_head[slice] + 1) % SLICE_RING;
		slice_count[slice]--;
	}
	pos = (slice_head[slice] + slice_count[slice]) % SLICE_RING;
	memcpy(slice_ring[slice][pos], buff, nsamples * sizeof(complex));
	slice_count[slice]++;
	LeaveCriticalSection(&slice_cs);
}

// added to the audio of RX1
static void slice_add_to_rx1(double* buff, int nsamples)
{
	int s, j, i;
	double target, step;
	if (!slice_init || !slice_tmp) return;
	memset(slice_tmp, 0, 2 * nsamples * sizeof(double));
	for (s = 0; s < SLICE_COUNT; s++)
	{
		if (!_InterlockedAnd(&slice_on[s], 1)) continue;
		EnterCriticalSection(&slice_cs);
		if (slice_count[s] > 0)
		{
			double* src = slice_ring[s][slice_head[s]];
			for (j = 0; j < 2 * nsamples; j++) slice_tmp[j] += src[j];
			slice_head[s] = (slice_head[s] + 1) % SLICE_RING;
			slice_count[s]--;
		}
		LeaveCriticalSection(&slice_cs);
	}
	// silent while MUTE / mute all, while transmitting and for a moment after it (the transmit / receive switch of the radio makes a click);
	// the level goes there and back in about 12 ms instead of jumping
	target = (_InterlockedAnd(&slice_mute, 1) || _InterlockedAnd(&slice_tx, 1) || (LONG)(GetTickCount() - (DWORD)slice_hold_until) < 0) ? 0.0 : 1.0;
	step = 1.0 / (0.012 * 48000.0);
	for (i = 0; i < nsamples; i++)
	{
		if (slice_gain < target)      { slice_gain += step; if (slice_gain > target) slice_gain = target; }
		else if (slice_gain > target) { slice_gain -= step; if (slice_gain < target) slice_gain = target; }
		buff[2 * i]     += slice_tmp[2 * i]     * slice_gain;
		buff[2 * i + 1] += slice_tmp[2 * i + 1] * slice_gain;
	}
}

void create_spc0()
{
	int i;
	for (i = 0; i < pcm->cmSPC[0]; i++)
	{
		int in_id = inid (2, i);
		// noise blanker
		ppip->spc0[i].panb = create_anb (
			0,									// run
			pcm->xcm_insize[in_id],				// buffsize
			pcm->in[in_id],						// input buffer
			pcm->in[in_id],						// output buffer
			pcm->xcm_inrate[in_id],				// sample rate
			0.0001,								// tau
			0.0001,								// hangtime
			0.0001,								// advtime
			0.05,								// backtau
			30.0);								// threshold

		// noise blanker II
		ppip->spc0[i].pnob = create_nob (
			0,									// run
			pcm->xcm_insize[in_id],				// buffsize
			pcm->in[in_id],						// input buffer
			pcm->in[in_id],						// output buffer
			pcm->xcm_inrate[in_id],				// sample rate
			0,									// mode
			0.0001,								// advslewtime
			0.0001,								// advtime
			0.0001,								// hangslewtime
			0.0001,								// hangtime
			0.025,								// max_imp_seq_time
			0.05,								// backtau
			30.0);								// threshold
	}
}

void destroy_spc0()
{
	int i;
	for (i = 0; i < pcm->cmSPC[0]; i++)
	{
		destroy_anb (ppip->spc0[i].panb);
		destroy_nob (ppip->spc0[i].pnob);
	}
}

void create_pipe()
{
	int i;
	create_siphonEXT(							// siphon for phase2 display for rcvr[0]
		0,										// id
		1,										// run
		pcm->xcm_insize[inid (0, 0)],			// buffer size
		512,									// sipsize
		512,									// fftsize
		0);										// specmode
	(*pip.create_Scope)(0);						// scope display for rcvr[0]
	ppip->rbuff = (double **) malloc0 (pcm->cmRCVR * sizeof (double *));
	for (i = 0; i < pcm->cmRCVR; i++)
	{
		ppip->rbuff[i] = (double *) malloc0 (pcm->rcvr[i].ch_outsize * sizeof (complex));
		if (pip.create_WavePlay) (*pip.create_WavePlay)(i);		// Brick-SDR: recording and playback were removed, the pointers stay empty
		if (pip.create_WaveRecord) (*pip.create_WaveRecord)(i);
		create_ivac(
			i,									// id
			0,									// run
			0,									// iq_type
			0,									// stereo
			pcm->xcm_inrate[inid(0, i)],		// rx i-q rate
			pcm->xcm_inrate[inid(1, 0)],		// mic rate
			pcm->rcvr[i].ch_outrate,			// receiver audio rate
			pcm->xmtr[0].ch_outrate,			// tx monitor rate
			48000,								// vac rate
			pcm->xcm_insize[inid(1, 0)],		// mic buffer size
			pcm->xcm_insize[inid(0, i)],		// iq buffer size
			pcm->rcvr[i].ch_outsize,			// receiver audio buffer size
			pcm->xmtr[0].ch_outsize,			// tx monitor buffer size
			1024);								// vac size
		ppip->rcvr[i].scope_run = 0;			// scope run
		ppip->rcvr[i].playwave_run = 0;			// playwave run
		ppip->rcvr[i].recordwave_run = 0;		// recordwave run
	}
	create_tci();
	create_radae();
	create_spc0();
}

void destroy_pipe()
{
	int i;
	destroy_spc0();
	destroy_radae();
	destroy_tci();
	for (i = 0; i < pcm->cmRCVR; i++)
	{
		_aligned_free (ppip->rbuff[i]);
		destroy_ivac (i);
	}
	_aligned_free (ppip->rbuff);
	destroy_siphonEXT (0);
}

void xplaywave(int rx, int state, double* data)
{
	// prevent 1000's of calls when not being used
	if (ppip->rcvr[rx].playwave_run)
	{
		(*pip.rcvr[rx].xplaywave)(state, data);
	}
}

void xrecordwave(int rx, int state, int pos, double* data)
{
	// prevent 1000's of calls when not being used
	if (ppip->rcvr[rx].recordwave_run)
	{
		(*pip.rcvr[rx].xrecordwave)(state, pos, data);
	}
}

void xscope(int rx, int state, double* data)
{
	// prevent 1000's of calls when not being used
	if (ppip->rcvr[rx].scope_run)
	{
		(*pip.rcvr[rx].xscope)(state, data);
	}
}

void xpipe (int stream, int pos, double** buffs)
{
	double* buff = buffs[stream];
	int i, j;
	int rx, tx, sp0;
	int st = stype (stream);
	if      (st == 0) rx  = rxid (stream);
	else if (st == 1) tx  = txid (stream);
	else if (st == 2) sp0 = sp0id (stream);

	if (stream == 0)	// PowerSDR RX1
	{
		switch (pos)
		{
		case 0:	// IQ data
			if (_InterlockedAnd (&pcm->tci_rx_out_run, 1) && pcm->OutboundTCIRxIQ)
				(*pcm->OutboundTCIRxIQ)(rx, pcm->xcm_insize[stream], buff);						// to TCI
			xplaywave(rx, 0, buff);																// wav player
			xrecordwave(rx, 0, 0, buff);														// wav recorder
			xsiphonEXT(rx, buff);																// siphon for phase2 display
			Spectrum0(_InterlockedAnd(&pip.rcvr[0].top_pan3_run, 0xffffffff), rx, 1, 0, buff);	// stitched pan
			xvacOUT(rx, 0, buff);																// data to VAC
			break;
		case 1: // Audio data
			xkdigi_rx(rx, buffs[0]);															// Kainos: RTTY / CW decoders' copy of the audio (kdigi.c)
			xradae_rx(rx, buffs[0]);															// [v2.10.3.16] FreeDV RADEV1 RX splice -- in-place on the rcvr audio buffer
																								// so that BOTH the speaker path (xMixAudio in xcmaster) AND
																								// the VAC/TCI/scope/recorder branches below see the decoded speech.
			/* RX1 AF post-decode multiply.  When RADE RX is on, the C#
			 * RXOutputGain setter forces WDSP xpanel.gain1 to 1.0 so the
			 * decoder input is unscaled, and pushes the slider value into
			 * g_radae_rx1_af_gain.  Apply that scalar to the decoded buffer
			 * here so RX1 AF is a clean post-decode level knob.  The xvacOUT /
			 * xtciOUT / xrecordwave branches below read ppip->rbuff[rx], which
			 * is memcpy'd from the post-multiply buffs[0], so they all hear
			 * RX1 AF as well. */
			if (GetRadaeRxEnabled(rx) != 0)
			{
				const float g_rx_af = GetRadaeRxAFGain(rx);
				if (g_rx_af != 1.0f)
				{
					const double gd = (double)g_rx_af;
					const int n = 2 * pcm->rcvr[rx].ch_outsize;
					for (j = 0; j < n; j++) buffs[0][j] *= gd;
				}
			}
			else xkdigi_rx_af(rx, buffs[0]);											// the AF level of a receiver whose audio the digital decoders read: applied after their copy (kdigi.c)
			xkdigi_preview(rx, buffs[0]);														// Kainos: a module's preview, heard with RX1 (kdigi.c)
			slice_add_to_rx1(buffs[0], pcm->rcvr[rx].ch_outsize);								// Brick-SDR: audio of the extra slices 3 and 4 (after the decoders' copy)
			memcpy (ppip->rbuff[rx], buffs[0], pcm->rcvr[rx].ch_outsize * sizeof (complex));
			for (i = 1; i < pcm->cmSubRCVR; i++)
				for (j = 0; j < 2 * pcm->rcvr[rx].ch_outsize; j++)
					ppip->rbuff[rx][j] += buffs[i][j];
			xscope(rx, 0, ppip->rbuff[rx]);														// scope
			xvacOUT(rx, 1, ppip->rbuff[rx]);													// data to VAC
			xtciOUT(rx, 1, ppip->rbuff[rx]);													// data to TCI rx audio
			xrecordwave(rx, 0, 1, ppip->rbuff[rx]);												// wav recorder
			break;
		}
	}
	else if (stream < pcm->cmRCVR)	// other PowerSDR receivers
	{
		switch (pos)
		{
		case 0: // IQ data
			if (_InterlockedAnd (&pcm->tci_rx_out_run, 1) && pcm->OutboundTCIRxIQ)
				(*pcm->OutboundTCIRxIQ)(rx, pcm->xcm_insize[stream], buff);						// to TCI
			xplaywave(rx, 0, buff);																// wav player
			xrecordwave(rx, 0, 0, buff);														// wav recorder
			xvacOUT(rx, 0, buff);																// data to VAC
			break;
		case 1: // Audio data
			xkdigi_rx(rx, buffs[0]);															// Kainos: RTTY / CW decoders' copy of the audio (kdigi.c)
			xradae_rx(rx, buffs[0]);															// [v2.10.3.16] FreeDV RADEV1 RX splice -- same as RX1 path above
			if (GetRadaeRxEnabled(rx) != 0)
			{
				const float g_rx_af = GetRadaeRxAFGain(rx);
				if (g_rx_af != 1.0f)
				{
					const double gd = (double)g_rx_af;
					const int n = 2 * pcm->rcvr[rx].ch_outsize;
					for (j = 0; j < n; j++) buffs[0][j] *= gd;
				}
			}
			else xkdigi_rx_af(rx, buffs[0]);
			if (rx == 2 || rx == 3) slice_push(rx - 2, buffs[0], pcm->rcvr[rx].ch_outsize);		// Brick-SDR: slices 3 and 4, mixed into RX1 audio (see above)
			memcpy (ppip->rbuff[rx], buffs[0], pcm->rcvr[rx].ch_outsize * sizeof (complex));
			for (i = 1; i < pcm->cmSubRCVR; i++)
				for (j = 0; j < 2 * pcm->rcvr[rx].ch_outsize; j++)
					ppip->rbuff[rx][j] += buffs[i][j];
			xvacOUT(rx, 1, ppip->rbuff[rx]);													// data to VAC
			xtciOUT(rx, 1, ppip->rbuff[rx]);													// data to TCI rx audio
			xrecordwave(rx, 0, 1, ppip->rbuff[rx]);												// wav recorder
			break;
		}
	}
	else if (stream == inid (1, 0))	// PowerSDR single transmitter
	{
		switch (pos)
		{
		case 0: // MIC data
			if (!_InterlockedAnd (&pcm->xmtr[0].use_tci_audio, 1))								// stop vacs and playback if tci TX audio is active
			{
				xplaywave(0, 1, buff);															// wav player 0
				xplaywave(1, 1, buff);															// wav player 1
				if (pip.xmtr[0].txvac == 0)  { xvacIN(0, buff, 0);  xvacIN(1, buff, 1); }
				if (pip.xmtr[0].txvac == 1)  { xvacIN(1, buff, 0);  xvacIN(0, buff, 1); }
			}
			xkdigi_mic(buff);																	// Kainos: the mic for modules (a voice keyer's recordings; kdigi.c)
			xradae_tx(buff);																	// [v2.10.3.16] FreeDV RADEV1 TX splice (no-op when disabled)
			xkdigi_tx(buff);																	// Kainos: RTTY transmit audio in place of the mic (kdigi.c; no-op when off)
			xrecordwave(0, 1, 0, buff);															// wav recorder 0 //[2.10.3.6]MW0LGE moved after vac
			xrecordwave(1, 1, 0, buff);															// wav recorder 1
			break;
		case 1: // IQ data
			xscope(0, 1, buffs[2]);																// scope
			xvacOUT(0, 2, buffs[2]);															// data to VAC 0
			xvacOUT(1, 2, buffs[2]);															// data to VAC 1
			for (i = 0; i < pcm->cmRCVR; i++)
				xtciOUT(i, 2, buffs[2]);														// tx monitor into each TCI rx audio stream
			xrecordwave(0, 1, 1, buffs[2]);														// wav recorder 0
			xrecordwave(1, 1, 1, buffs[2]);														// wav recorder 1
			break;
		}
	}
	else if (stream == inid(2, 0))	// PowerSDR Stitched Rcvrs, Left side
	{
		xanb(ppip->spc0[sp0].panb);									// nb
		xnob(ppip->spc0[sp0].pnob);									// nb II
		Spectrum0 (_InterlockedAnd (&pip.rcvr[0].top_pan3_run, 0xffffffff), 0, 0, 0, buff);// stitched pan
	}
	else if (stream == inid(2, 1))	// PowerSDR Stitched Rcvrs, Right side
	{
		xanb (ppip->spc0[sp0].panb);								// nb
		xnob (ppip->spc0[sp0].pnob);								// nb2
		Spectrum0 (_InterlockedAnd (&pip.rcvr[0].top_pan3_run, 0xffffffff), 0, 2, 0, buff);// stitched pan
	}
}

PORT
void SendCBCreateScope (void (__stdcall *create_Scope)(int id))
{
	pip.create_Scope = create_Scope;
}

PORT
void SendCBScope (int id, void (__stdcall *xscope)(int state, double* data))
{
	pip.rcvr[id].xscope = xscope;
}

PORT
void SetScopeRun(int id, int run)
{
	pip.rcvr[id].scope_run = run;
}

PORT
void SendCBCreateWRecord (void (__stdcall *create_WaveRecord)(int id))
{
	pip.create_WaveRecord = create_WaveRecord;
}

PORT
void SendCBWaveRecorder (int id, void (__stdcall *xrecordwave)(int state, int pos, double* data))
{
	pip.rcvr[id].xrecordwave = xrecordwave;
}

PORT
void SetWaveRecorderRun(int id, int run)
{
	pip.rcvr[id].recordwave_run = run;
}

PORT
void SendCBCreateWPlay (void (__stdcall *create_WavePlay)(int id))
{
	pip.create_WavePlay = create_WavePlay;
}

PORT
void SendCBWavePlayer (int id, void (__stdcall *xplaywave)(int state, double* data))
{
	pip.rcvr[id].xplaywave = xplaywave;
}

PORT
void SetWavePlayerRun(int id, int run)
{
	pip.rcvr[id].playwave_run = run;
}

PORT
void SetTopPan3Run (int run)
{
	_InterlockedExchange (&pip.rcvr[0].top_pan3_run, run);
}

PORT
void SetTXVAC (int txid, int txvac)
{
	_InterlockedExchange (&pip.xmtr[txid].txvac, txvac);
}
