import { channelNameKey, namesRelated } from '../epg/lib/recording.ts'

export type ResolvedChannelLogo = {
  dark: string
  light: string
}

type BuiltinChannelLogo = ResolvedChannelLogo & {
  names: readonly string[]
}

const logo = (slug: string, names: readonly string[], hasLightVariant: boolean): BuiltinChannelLogo => ({
  names,
  dark: `/logos/channels/${slug}.webp`,
  light: hasLightVariant ? `/logos/channels/${slug}-light.webp` : `/logos/channels/${slug}.webp`,
})

const builtinChannelLogos: BuiltinChannelLogo[] = [
  logo('cctv-1', ['CCTV1'], true),
  logo('cctv-10', ['CCTV10'], true),
  logo('cctv-11', ['CCTV11'], true),
  logo('cctv-12', ['CCTV12'], true),
  logo('cctv-13', ['CCTV13'], true),
  logo('cctv-14', ['CCTV14'], true),
  logo('cctv-15', ['CCTV15'], true),
  logo('cctv-16', ['CCTV16'], true),
  logo('cctv-4k', ['CCTV-4K'], true),
  logo('cctv-17', ['CCTV17'], true),
  logo('cctv-2', ['CCTV2'], true),
  logo('cctv-3', ['CCTV3'], true),
  logo('cctv-4', ['CCTV4'], true),
  logo('cctv-5-plus', ['CCTV5+'], true),
  logo('cctv-5', ['CCTV5'], true),
  logo('cctv-6', ['CCTV6'], true),
  logo('cctv-7', ['CCTV7'], true),
  logo('cctv-8', ['CCTV8'], true),
  logo('cctv-9', ['CCTV9'], true),
  logo('cdtv-1', ['CDTV1'], true),
  logo('cdtv-2', ['CDTV2'], true),
  logo('cdtv-3', ['CDTV3'], true),
  logo('cdtv-4', ['CDTV4'], true),
  logo('cdtv-5', ['CDTV5'], true),
  logo('cdtv-6', ['CDTV6'], true),
  logo('cetv-1', ['CETV1', '中国教育1', '中国教育1频道', '中国教育电视台1频道'], true),
  logo('cetv-2', ['CETV2', '中国教育2', '中国教育2频道'], true),
  logo('cgtn-fr', ['CGTN法语'], true),
  logo('chc-dongzuo', ['CHC动作电影'], true),
  logo('chc-jiating', ['CHC家庭影院'], true),
  logo('chc-yingmi', ['CHC影迷电影'], true),
  logo('sctv-2', ['SCTV2'], true),
  logo('sctv-3', ['SCTV3'], true),
  logo('sctv-4', ['SCTV4'], true),
  logo('sctv-5', ['SCTV5'], true),
  logo('sctv-7', ['SCTV7'], true),
  logo('weishi-sansha', ['三沙卫视'], true),
  logo('weishi-dongnan', ['东南卫视'], true),
  logo('weishi-dongfang', ['东方卫视'], false),
  logo('dongfang-caijing', ['东方财经'], true),
  logo('zhongguo-jiaotong', ['中国交通'], true),
  logo('zhongguo-tianqi', ['中国天气'], true),
  logo('leyou', ['乐游'], true),
  logo('shuhua', ['书画频道'], true),
  logo('weishi-yunnan', ['云南卫视'], true),
  logo('youman-katong', ['优漫卡通'], true),
  logo('weishi-bingtuan', ['兵团卫视'], true),
  logo('weishi-neimenggu', ['内蒙古卫视', '内蒙卫视'], false),
  logo('dongman-xiuchang', ['动漫秀场'], true),
  logo('weishi-beijing', ['北京卫视'], false),
  logo('beijing-jishi-kejiao', ['北京纪实科教'], true),
  logo('weishi-xiamen', ['厦门卫视'], false),
  logo('weishi-jilin', ['吉林卫视'], false),
  logo('sichuan-xiangcun', ['四川乡村'], true),
  logo('weishi-sichuan', ['四川卫视'], false),
  logo('sihai-diaoyu', ['四海钓鱼'], true),
  logo('tianyuan-weiqi', ['天元围棋'], true),
  logo('weishi-tianjin', ['天津卫视'], true),
  logo('weishi-ningxia', ['宁夏卫视'], true),
  logo('weishi-anhui', ['安徽卫视'], false),
  logo('weishi-shandong', ['山东卫视'], true),
  logo('weishi-shanxi', ['山西卫视'], false),
  logo('emei-dianying', ['峨眉电影'], true),
  logo('weishi-guangdong', ['广东卫视'], true),
  logo('weishi-guangxi', ['广西卫视'], true),
  logo('weishi-kangba', ['康巴卫视'], true),
  logo('weishi-yanbian', ['延边卫视'], false),
  logo('kuaile-chuidiao', ['快乐垂钓'], true),
  logo('weishi-xinjiang', ['新疆卫视'], true),
  logo('weishi-jiangsu', ['江苏卫视'], false),
  logo('weishi-jiangxi', ['江西卫视'], true),
  logo('weishi-hebei', ['河北卫视'], true),
  logo('weishi-henan', ['河南卫视'], false),
  logo('fazhi-tiandi', ['法治天地'], true),
  logo('weishi-zhejiang', ['浙江卫视'], false),
  logo('weishi-hainan', ['海南卫视'], true),
  logo('weishi-shenzhen', ['深圳卫视'], true),
  logo('youxi-fengyun', ['游戏风云'], true),
  logo('weishi-hubei', ['湖北卫视'], false),
  logo('weishi-hunan', ['湖南卫视'], false),
  logo('huanqiu-lvyou', ['环球旅游'], true),
  logo('weishi-gansu', ['甘肃卫视'], false),
  logo('jingcai-yingshi', ['精彩影视'], true),
  logo('cha-pindao', ['茶频道'], true),
  logo('weishi-xizang', ['西藏卫视'], false),
  logo('weishi-guizhou', ['贵州卫视'], true),
  logo('weishi-liaoning', ['辽宁卫视'], false),
  logo('dushi-juchang', ['都市剧场'], true),
  logo('weishi-chongqing', ['重庆卫视'], true),
  logo('jinse-xuetang', ['金色学堂'], true),
  logo('jinying-katong', ['金鹰卡通', '湖南金鹰卡通', '湖南金鹰卡通频道'], true),
  logo('jinying-jishi', ['金鹰纪实'], true),
  logo('weishi-shaanxi', ['陕西卫视'], false),
  logo('weishi-qinghai', ['青海卫视'], true),
  logo('weishi-heilongjiang', ['黑龙江卫视'], false),
  logo('cgtn', ['CGTN'], true),
  logo('cgtn-es', ['CGTN西班牙语', 'CGTN西班牙语频道'], true),
  logo('cgtn-ru', ['CGTN俄语', 'CGTN俄语频道'], true),
  logo('cgtn-ar', ['CGTN阿拉伯语', 'CGTN阿拉伯语频道'], true),
  logo('cgtn-doc', ['CGTN外语纪录', 'CGTN外语纪录频道'], true),
  logo('cctv-huaijiujuchang', ['怀旧剧场', 'CCTV怀旧剧场', 'CCTV怀旧剧场频道'], true),
  logo('cctv-fengyunzuqiu', ['风云足球', 'CCTV风云足球', 'CCTV风云足球频道'], true),
  logo('cctv-shijiedili', ['世界地理', 'CCTV世界地理', 'CCTV世界地理频道'], true),
  logo('cctv-bingqikeji', ['兵器科技', 'CCTV兵器科技', 'CCTV兵器科技频道'], true),
  logo('cctv-nvxingshishang', ['女性时尚', 'CCTV女性时尚', 'CCTV女性时尚频道'], true),
  logo('cctv-weishengjiankang', ['卫生健康', 'CCTV卫生健康', 'CCTV卫生健康频道'], true),
  logo('cctv-taiqiu', ['央视台球', 'CCTV央视台球', 'CCTV央视台球频道'], true),
  logo('cctv-wenhuajingpin', ['央视文化精品', 'CCTV央视文化精品', 'CCTV央视文化精品频道'], true),
  logo('cctv-diyijuchang', ['第一剧场', 'CCTV第一剧场', 'CCTV第一剧场频道'], true),
  logo('cctv-dianshizhinan', ['电视指南', 'CCTV电视指南', 'CCTV电视指南频道'], true),
  logo('cctv-fengyunjuchang', ['风云剧场', 'CCTV风云剧场', 'CCTV风云剧场频道'], true),
  logo('cctv-golf-tennis', ['高尔夫·网球', '高尔夫网球', 'CCTV高尔夫·网球', 'CCTV高尔夫·网球频道'], true),
  logo('cctv-fengyunyinyue', ['风云音乐', 'CCTV风云音乐', 'CCTV风云音乐频道'], true),
  logo('cctv-8k', ['CCTV-8K'], true),
  logo('kaku-shaoer', ['卡酷少儿'], false),
  logo('weishi-huanghe', ['黄河卫视'], false),
  logo('weishi-haixia', ['海峡卫视'], false),
  logo('weishi-nanfang', ['南方卫视', '南方卫视（上星版）', '广东南方卫视'], true),
  logo('weishi-nonglin', ['农林卫视'], true),
  logo('haha-xuandong', ['哈哈炫动'], true),
  logo('weishi-zangyu', ['藏语卫视'], false),
]

const exactLogoByKey = new Map<string, BuiltinChannelLogo>()
for (const entry of builtinChannelLogos) {
  for (const name of entry.names) {
    const key = channelNameKey(name)
    if (key && !exactLogoByKey.has(key)) {
      exactLogoByKey.set(key, entry)
    }
  }
}

export function resolveChannelLogo(channelName: string | null | undefined): ResolvedChannelLogo | null {
  const name = channelName?.trim()
  if (!name) {
    return null
  }

  const key = channelNameKey(name)
  if (!key) {
    return null
  }

  const exact = exactLogoByKey.get(key)
  if (exact) {
    return { dark: exact.dark, light: exact.light }
  }

  for (const entry of builtinChannelLogos) {
    if (entry.names.some(candidate => namesRelated(candidate, name))) {
      return { dark: entry.dark, light: entry.light }
    }
  }

  return null
}
