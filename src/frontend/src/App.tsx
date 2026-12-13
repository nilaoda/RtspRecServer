import { BrowserRouter } from 'react-router-dom'
import { AppProvider } from './app/AppContext'
import LayoutShell from './features/layout/LayoutShell'
import { Toaster } from "@/components/ui/sonner"

const App = () => {
  return (
    <BrowserRouter>
      <AppProvider>
        <LayoutShell />
        <Toaster />
      </AppProvider>
    </BrowserRouter>
  )
}

export default App
