import './App.css'
import Editor from '@standardbeagle/edit-db'

function App() {

  return (
    <>
      <h1>Host Edit DB</h1>
      <p>Host Edit DB</p>
      <Editor uri='http://localhost:5077/graphql' />
    </>
  )
}

export default App
