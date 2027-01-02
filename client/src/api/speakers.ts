import type { SpeakerCodeRequest, SpeakerCodeView, SpeakerRequest, SpeakersView, WakeWordRequest } from '../protocol/generated';
import { api } from './client';

/** The speakers in the home (docs/SPEAKERS.md). Each change answers with how they all are now. */
export const speakersApi = {
  get: () => api<SpeakersView>('/api/speakers'),
  update: (id: string, change: SpeakerRequest) => api<SpeakersView>(`/api/speakers/${id}`, { method: 'PUT', body: change }),
  remove: (id: string) => api<SpeakersView>(`/api/speakers/${id}`, { method: 'DELETE' }),
  chime: (id: string) => api<void>(`/api/speakers/${id}/chime`, { method: 'POST' }),
  code: (place: Partial<SpeakerCodeRequest>) => api<SpeakerCodeView>('/api/speakers/codes', { body: place }),
  addWakeWord: (files: WakeWordRequest) => api<SpeakersView>('/api/speakers/wake-words', { body: files }),
  removeWakeWord: (id: string) => api<SpeakersView>(`/api/speakers/wake-words/${id}`, { method: 'DELETE' }),
};
