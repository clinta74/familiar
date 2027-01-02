import { api, errorFrom } from '../api/client';
import type {
  ConfirmRequest,
  ImageView,
  InterruptRequest,
  JobView,
  SendMessageRequest,
  ShoppingItemRequest,
  ShoppingItemView,
  ShoppingTickRequest,
  ToolResultRequest,
} from '../protocol/generated';
import type { MessageView } from './events';

const timeZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export const conversationApi = {
  history: (limit = 50) => api<MessageView[]>(`/api/conversation/messages?limit=${limit}&rooms=true`),

  /** A typed message, with a picture uploaded first if there is one. `speak` asks for the reply to be spoken as well. */
  send: (text: string, speak: boolean, imageId?: string) =>
    api<MessageView>('/api/conversation/messages', {
      body: { text, timeZone: timeZone(), speak, imageId: imageId ?? null } satisfies SendMessageRequest,
    }),

  /** A picture to send (BACKLOG item 35), already shrunk to a JPEG: the body is the picture. */
  uploadImage: async (jpeg: Blob): Promise<ImageView> => {
    const response = await fetch('/api/conversation/images', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'image/jpeg' },
      body: jpeg,
    });
    if (!response.ok) throw await errorFrom(response);
    return (await response.json()) as ImageView;
  },

  /**
   * A spoken message: the recording itself is the body. Resolves to the transcribed message, or
   * null if nothing was heard.
   */
  sendSpoken: async (recording: Blob, overReply = false): Promise<MessageView | null> => {
    // overReply: they started speaking while the familiar's reply was playing - only then can the
    // server's echo check (its own voice through the speakers) be right to throw the words away.
    const response = await fetch(`/api/conversation/audio?timeZone=${encodeURIComponent(timeZone())}&overReply=${overReply}`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': recording.type || 'audio/webm' },
      body: recording,
    });
    if (!response.ok) throw await errorFrom(response);
    return response.status === 204 ? null : ((await response.json()) as MessageView);
  },

  /** Stop. `heard` cuts the stored reply to what the user heard of it before talking over it. */
  interrupt: (heard?: { replyId: string; text: string }) =>
    api<void>('/api/conversation/interrupt', heard
      ? { body: { replyId: heard.replyId, heard: heard.text } satisfies InterruptRequest }
      : { method: 'POST' }),
  startOver: () => api<void>('/api/conversation/new', { method: 'POST' }),

  cancelJob: (id: string) => api<void>(`/api/jobs/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  jobs: () => api<JobView[]>('/api/jobs'),

  /** The shopping list. Every change also comes back on the stream (`shopping`), to every tab. */
  shopping: () => api<ShoppingItemView[]>('/api/shopping'),
  addShopping: (text: string) => api<ShoppingItemView[]>('/api/shopping', { body: { text } satisfies ShoppingItemRequest }),
  tickShopping: (id: string, got: boolean) =>
    api<ShoppingItemView>(`/api/shopping/${encodeURIComponent(id)}`, { method: 'PUT', body: { got } satisfies ShoppingTickRequest }),
  /** Puts something only you see on the household's list. */
  shareShopping: (id: string) => api<ShoppingItemView[]>(`/api/shopping/${encodeURIComponent(id)}/share`, { method: 'POST' }),
  removeShopping: (id: string) => api<void>(`/api/shopping/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  clearShopping: (everything = false) => api<void>(`/api/shopping${everything ? '?everything=true' : ''}`, { method: 'DELETE' }),

  /** What this browser did when the server asked it to (`tool.invoke`): where it is. */
  toolResult: (result: ToolResultRequest) => api<void>('/api/conversation/tool-result', { body: result }),

  /** Allow, or don't, a tool the familiar asked about. */
  confirm: (callId: string, approve: boolean) => api<void>('/api/conversation/confirm', { body: { callId, approve } satisfies ConfirmRequest }),
};
