import ChannelLogo from '../../shared/ChannelLogo'
import type { EpgChannel } from '../types/epg'

export default function ChannelMark({ channel, className }: { channel: EpgChannel; className?: string }) {
  return (
    <ChannelLogo
      name={channel.name}
      fallbackSrc={channel.iconUrl}
      className={className}
      fallbackClassName="text-sm"
    />
  )
}
