import type { CreateHomeAccountRequest, CreateHouseholdRequest, HouseholdHomeRequest, HouseholdInviteRequest, HouseholdNameRequest, HouseholdView } from '../protocol/generated';
import { api } from './client';

/** The people someone lives with (BACKLOG item 46). Each change answers with how the household is now. */
export const householdApi = {
  get: () => api<HouseholdView>('/api/household'),
  create: (name: string, yourName: string) => api<HouseholdView>('/api/household', { body: { name, yourName } satisfies CreateHouseholdRequest }),
  rename: (name: string) => api<HouseholdView>('/api/household', { method: 'PUT', body: { name } satisfies HouseholdNameRequest }),
  renameMe: (name: string) => api<HouseholdView>('/api/household/me', { method: 'PUT', body: { name } satisfies HouseholdNameRequest }),
  /** A new account for the home, or one that's in the household already (null for none). For administrators. */
  createHome: (name: string, homeAssistant: boolean) => api<HouseholdView>('/api/household/home', { body: { name, homeAssistant } satisfies CreateHomeAccountRequest }),
  setHome: (accountId: string | null) => api<HouseholdView>('/api/household/home', { method: 'PUT', body: { accountId } satisfies HouseholdHomeRequest }),
  invite: (username: string) => api<HouseholdView>('/api/household/invitations', { body: { username } satisfies HouseholdInviteRequest }),
  accept: (id: string, name: string) => api<HouseholdView>(`/api/household/invitations/${id}/accept`, { body: { name } satisfies HouseholdNameRequest }),
  withdraw: (id: string) => api<HouseholdView>(`/api/household/invitations/${id}`, { method: 'DELETE' }),
  remove: (accountId: string) => api<HouseholdView>(`/api/household/members/${accountId}`, { method: 'DELETE' }),
};
