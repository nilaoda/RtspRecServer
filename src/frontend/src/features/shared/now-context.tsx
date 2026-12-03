import { createContext, useCallback, useContext, useEffect, useState, type ReactNode, type RefObject } from 'react'

const NowContext = createContext<Date>(new Date())
// 稳定的取时间函数：供弹窗/提交回调等一次性读取当前时间的场景，
// 订阅它不会像 useNow 一样引发每秒重渲染
const NowGetterContext = createContext<() => Date>(() => new Date())

const NowContextProvider = ({
  serverOffsetRef,
  children,
}: {
  serverOffsetRef: RefObject<number>
  children: ReactNode
}) => {
  // 首帧先用本地时间，挂载后立即用服务器偏移校正，避免在渲染期间读取 ref
  const [now, setNow] = useState<Date>(() => new Date())
  // 必须保持引用稳定：本 Provider 随每秒 tick 重渲染，内联函数会让
  // NowGetterContext 的 value 每秒变化，把所有 useNowGetter 消费者拖下水
  const getNow = useCallback(() => new Date(Date.now() + (serverOffsetRef.current ?? 0)), [serverOffsetRef])
  useEffect(() => {
    const timer = window.setInterval(() => {
      setNow(getNow())
    }, 1000)
    return () => window.clearInterval(timer)
  }, [getNow])
  return (
    <NowGetterContext.Provider value={getNow}>
      <NowContext.Provider value={now}>{children}</NowContext.Provider>
    </NowGetterContext.Provider>
  )
}

/** 每秒更新的当前时间。仅在确实需要随时间重渲染的组件里使用。 */
export const useNow = () => useContext(NowContext)

/** 稳定的 () => Date，读取经过服务器偏移校正的当前时间，不引发重渲染。 */
export const useNowGetter = () => useContext(NowGetterContext)

/**
 * 低频更新的当前时间（保留服务器偏移校正）。
 * 用于只需要分钟级精度、但不需要每秒重渲染的页面，例如节目表网格。
 */
export const useCoarseNow = (intervalMs: number) => {
  const getNow = useNowGetter()
  const [now, setNow] = useState(() => getNow())
  useEffect(() => {
    const timer = window.setInterval(() => setNow(getNow()), intervalMs)
    return () => window.clearInterval(timer)
  }, [getNow, intervalMs])
  return now
}

export default NowContextProvider
