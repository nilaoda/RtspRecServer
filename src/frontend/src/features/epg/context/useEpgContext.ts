import { createContext, useContext } from 'react'
import type { EpgChannel, EpgProgram, CurrentProgramInfo } from '../types/epg'

export interface EpgContextType {
  channels: EpgChannel[]
  currentPrograms: CurrentProgramInfo[]
  categories: string[]
  loading: boolean
  refreshing: boolean
  programsRevision: number
  error: string | null
  refresh: () => Promise<void>
  getChannelPrograms: (channelId: string) => Promise<EpgProgram[]>
  getCategoryChannels: (category: string) => Promise<EpgChannel[]>
}

export const EpgContext = createContext<EpgContextType | undefined>(undefined)

export const useEpgContext = () => {
  const context = useContext(EpgContext)
  if (context === undefined) {
    throw new Error('useEpgContext must be used within an EpgProvider')
  }
  return context
}
